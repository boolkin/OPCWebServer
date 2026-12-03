using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace OPCWebServer
{
    /// <summary>
    /// Главное окно. Работа с сервером идёт через ServerHost (явные состояния),
    /// длительные операции (стоп, переподключение, обход тегов) выполняются
    /// в фоне — окно не замирает.
    /// </summary>
    public sealed class MainForm : Form
    {
        private readonly ServerHost _host = new ServerHost();
        private readonly BindingSource _tagsBinding = new BindingSource();
        private System.Windows.Forms.Timer _tagsApplyTimer;
        private bool _loadingUi;
        private string _serviceSignature = "";
        private Label _lblSaved;
        private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();

        private AppConfig _config;
        private List<string> _startupWarnings;
        private TagManager _tagManager;
        private TrayService _tray;
        private ToolTip _tips;
        private System.Windows.Forms.Timer _uiTimer;

        private volatile bool _busy;
        private volatile bool _browseRunning;
        private volatile bool _browseCancel;
        private volatile string _busyText;
        private bool _exiting;
        private bool _warningsShown;

        private TextBox _txtAppName;
        private TextBox _txtOpcServer;
        private TextBox _txtBindHost;
        private TextBox _txtUdpIp;
        private TextBox _txtEditorPassword;
        private TextBox _txtFilter;
        private TextBox _txtLog;

        private NumericUpDown _numRefresh;
        private NumericUpDown _numPort;
        private NumericUpDown _numUdpPort;

        private CheckBox _cbWeb;
        private CheckBox _cbUdp;
        private CheckBox _chkVerbose;

        private ListBox _lbTags;
        private DataGridView _dgv;

        private Button _btnStart;
        private Button _btnStop;
        private Button _btnSave;
        private Button _btnLoad;
        private Button _btnWebOnly;
        private Button _btnRefreshTags;
        private Button _btnBrowseServers;
        private Button _btnAddTag;

        private ToolStripStatusLabel _lblState;
        private ToolStripStatusLabel _lblHealth;
        private ToolStripStatusLabel _lblEndpoints;
        private Label _lblBrowse;

        public MainForm()
        {
            ConfigService.LoadResult loaded = ConfigService.Load();
            _config = loaded.Config;
            _startupWarnings = loaded.Warnings;

            InitInterface();
            InitTray();
            UpdateUiFromConfig();

            Text = _config.OpcSettings.AppName + " — OPCWebServer";
            Size = new Size(980, 660);
            MinimumSize = new Size(860, 580);
            StartPosition = FormStartPosition.CenterScreen;

            Log.LineWritten += OnLogLine;
            _host.StateChanged += OnHostStateChanged;

            _uiTimer = new System.Windows.Forms.Timer();
            _uiTimer.Interval = 500;
            _uiTimer.Tick += delegate { OnUiTick(); };
            _uiTimer.Start();

            Shown += delegate { OnFormShown(); };
            FormClosing += OnFormClosing;
        }

        #region Интерфейс

        private void InitInterface()
        {
            _tips = new ToolTip();
            _tips.AutoPopDelay = 20000;
            _tips.InitialDelay = 400;
            _tips.ReshowDelay = 100;

            // Изменения тегов применяем с небольшой задержкой: если добавили
            // несколько подряд, переподписка произойдёт один раз.
            _tagsApplyTimer = new System.Windows.Forms.Timer();
            _tagsApplyTimer.Interval = 700;
            _tagsApplyTimer.Tick += delegate { _tagsApplyTimer.Stop(); ApplyTagsLive(); };

            // Верхняя панель: кнопки слева, «Выход» — у правого края.
            TableLayoutPanel topBar = new TableLayoutPanel();
            topBar.Dock = DockStyle.Top;
            topBar.Height = 46;
            topBar.ColumnCount = 2;
            topBar.RowCount = 1;
            topBar.Padding = new Padding(6, 4, 6, 4);
            topBar.BackColor = Color.FromArgb(235, 235, 235);
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            topBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            FlowLayoutPanel top = new FlowLayoutPanel();
            top.Dock = DockStyle.Fill;
            top.WrapContents = false;
            top.Padding = new Padding(0);
            top.Margin = new Padding(0);
            top.BackColor = Color.FromArgb(235, 235, 235);

            _btnLoad = MakeButton("Импорт", 90, 30);
            _btnSave = MakeButton("Сохранить", 90, 30);
            _btnStart = MakeButton("СТАРТ", 90, 30);
            _btnStop = MakeButton("СТОП", 90, 30);

            _btnLoad.Click += delegate { ImportSettings(); };
            _btnSave.Click += delegate { SaveAndApply(); };
            _btnStart.Click += delegate { StartServer(); };
            _btnStop.Click += delegate { StopServer(); };

            top.Controls.Add(_btnLoad);
            top.Controls.Add(_btnSave);
            top.Controls.Add(_btnStart);
            top.Controls.Add(_btnStop);

            Button exitButton = MakeButton("Выход", 90, 30);
            exitButton.Anchor = AnchorStyles.None;
            exitButton.Margin = new Padding(0);
            exitButton.Click += delegate { ExitApplication(); };
            SetTip(exitButton, "Закрыть программу и остановить сбор данных.\n" +
                               "То же самое, что «Выход» в меню трея.");

            topBar.Controls.Add(top, 0, 0);
            topBar.Controls.Add(exitButton, 1, 0);

            TabControl tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            tabs.TabPages.Add(BuildSettingsTab());
            tabs.TabPages.Add(BuildTagsTab());
            tabs.TabPages.Add(BuildDiagnosticsTab());

            StatusStrip status = new StatusStrip();
            _lblState = new ToolStripStatusLabel("Остановлено");
            _lblState.Font = new Font(SystemFonts.StatusFont, FontStyle.Bold);
            _lblHealth = new ToolStripStatusLabel("");
            _lblHealth.Spring = true;
            _lblHealth.TextAlign = ContentAlignment.MiddleLeft;
            _lblEndpoints = new ToolStripStatusLabel("");

            status.Items.Add(_lblState);
            status.Items.Add(new ToolStripSeparator());
            status.Items.Add(_lblHealth);
            status.Items.Add(_lblEndpoints);

            Controls.Add(tabs);
            Controls.Add(topBar);
            Controls.Add(status);

            _tagManager = new TagManager(_config.Tags);
            WireDirtyTracking();
        }

        private void WireDirtyTracking()
        {
            _txtAppName.TextChanged += delegate { MarkDirty(); };
            _txtOpcServer.TextChanged += delegate { MarkDirty(); };
            _txtBindHost.TextChanged += delegate { MarkDirty(); };
            _txtUdpIp.TextChanged += delegate { MarkDirty(); };

            _numRefresh.ValueChanged += delegate { MarkDirty(); };
            _numPort.ValueChanged += delegate { MarkDirty(); };
            _numUdpPort.ValueChanged += delegate { MarkDirty(); };

            _cbWeb.CheckedChanged += delegate { MarkDirty(); };
            _cbUdp.CheckedChanged += delegate { MarkDirty(); };

            _dgv.CellValueChanged += delegate { MarkDirty(); };
        }

        private TabPage BuildSettingsTab()
        {
            TabPage page = new TabPage("Настройки");

            TableLayoutPanel grid = new TableLayoutPanel();
            grid.Dock = DockStyle.Fill;
            grid.ColumnCount = 2;
            grid.Padding = new Padding(16);
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            _txtAppName = new TextBox();
            _txtAppName.Width = 220;
            AddRow(grid, "AppName:", _txtAppName);

            _txtOpcServer = new TextBox();
            _txtOpcServer.Width = 320;
            _btnBrowseServers = MakeButton("...", 34, 24);
            _btnBrowseServers.Click += delegate { BrowseServers(); };
            FlowLayoutPanel opcRow = new FlowLayoutPanel();
            opcRow.AutoSize = true;
            opcRow.WrapContents = false;
            opcRow.Margin = new Padding(0);
            opcRow.Controls.Add(_txtOpcServer);
            opcRow.Controls.Add(_btnBrowseServers);
            AddRow(grid, "OPC Server ID:", opcRow);

            _numRefresh = new NumericUpDown();
            _numRefresh.Minimum = 100;
            _numRefresh.Maximum = 600000;
            _numRefresh.Increment = 100;
            _numRefresh.Width = 100;
            AddRow(grid, "Период опроса, мс:", _numRefresh);

            _numPort = new NumericUpDown();
            _numPort.Minimum = 1;
            _numPort.Maximum = 65535;
            _numPort.Width = 100;
            AddRow(grid, "Web порт:", _numPort);

            _txtBindHost = new TextBox();
            _txtBindHost.Width = 220;
            FlowLayoutPanel bindRow = new FlowLayoutPanel();
            bindRow.AutoSize = true;
            bindRow.WrapContents = false;
            bindRow.Margin = new Padding(0);
            bindRow.Controls.Add(_txtBindHost);
            Label bindHint = new Label();
            bindHint.Text = "* = все интерфейсы (нужен urlacl), localhost = только этот ПК";
            bindHint.AutoSize = true;
            bindHint.ForeColor = Color.DimGray;
            bindHint.Margin = new Padding(8, 5, 0, 0);
            bindRow.Controls.Add(bindHint);
            AddRow(grid, "Web Bind Host:", bindRow);

            _txtUdpIp = new TextBox();
            _txtUdpIp.Width = 160;
            AddRow(grid, "UDP IP:", _txtUdpIp);

            _numUdpPort = new NumericUpDown();
            _numUdpPort.Minimum = 1;
            _numUdpPort.Maximum = 65535;
            _numUdpPort.Width = 100;
            AddRow(grid, "UDP порт:", _numUdpPort);

            _cbWeb = new CheckBox();
            _cbWeb.Text = "Включить web-сервер";
            _cbWeb.AutoSize = true;
            AddRow(grid, "", _cbWeb);

            _cbUdp = new CheckBox();
            _cbUdp.Text = "Включить отправку UDP";
            _cbUdp.AutoSize = true;
            AddRow(grid, "", _cbUdp);

            _txtEditorPassword = new TextBox();
            _txtEditorPassword.UseSystemPasswordChar = true;
            _txtEditorPassword.Width = 220;
            FlowLayoutPanel passwordRow = new FlowLayoutPanel();
            passwordRow.AutoSize = true;
            passwordRow.WrapContents = false;
            passwordRow.Margin = new Padding(0);
            passwordRow.Controls.Add(_txtEditorPassword);
            Label passwordHint = new Label();
            passwordHint.Text = "Пусто — оставить текущий. Проверяется на сервере, в файле только хеш";
            passwordHint.AutoSize = true;
            passwordHint.ForeColor = Color.DimGray;
            passwordHint.Margin = new Padding(8, 5, 0, 0);
            passwordRow.Controls.Add(passwordHint);
            AddRow(grid, "Новый пароль редактора:", passwordRow);

            Label hint = new Label();
            hint.Text = "Настройки: " + Paths.ConfigPath + Environment.NewLine +
                        "Дашборд: " + Paths.DashboardPath;
            hint.AutoSize = true;
            hint.MaximumSize = new Size(640, 0);
            hint.ForeColor = Color.DimGray;
            hint.Margin = new Padding(0, 12, 0, 0);
            AddRow(grid, "", hint);

            _lblSaved = new Label();
            _lblSaved.AutoSize = true;
            _lblSaved.ForeColor = Color.DimGray;
            _lblSaved.Margin = new Padding(0, 6, 0, 0);
            AddRow(grid, "", _lblSaved);

            page.Controls.Add(grid);
            return page;
        }

        private TabPage BuildTagsTab()
        {
            TabPage page = new TabPage("Теги");

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.ColumnCount = 2;
            layout.RowCount = 1;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            TableLayoutPanel left = new TableLayoutPanel();
            left.Dock = DockStyle.Fill;
            left.ColumnCount = 1;
            left.RowCount = 4;
            left.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            left.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            left.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

            _txtFilter = new TextBox();
            _txtFilter.Dock = DockStyle.Fill;
            left.Controls.Add(_txtFilter, 0, 0);

            _lbTags = new ListBox();
            _lbTags.Dock = DockStyle.Fill;
            left.Controls.Add(_lbTags, 0, 1);

            _lblBrowse = new Label();
            _lblBrowse.Text = "";
            _lblBrowse.Dock = DockStyle.Fill;
            _lblBrowse.TextAlign = ContentAlignment.MiddleLeft;
            left.Controls.Add(_lblBrowse, 0, 2);

            FlowLayoutPanel leftButtons = new FlowLayoutPanel();
            leftButtons.Dock = DockStyle.Fill;
            leftButtons.WrapContents = false;

            _btnRefreshTags = MakeButton("Обновить список", 150, 30);
            _btnRefreshTags.Click += delegate { RefreshTagList(); };
            _btnAddTag = MakeButton("Добавить →", 110, 30);
            _btnAddTag.Click += delegate { AddSelectedTag(); };

            leftButtons.Controls.Add(_btnRefreshTags);
            leftButtons.Controls.Add(_btnAddTag);
            left.Controls.Add(leftButtons, 0, 3);

            _dgv = new DataGridView();
            _dgv.Dock = DockStyle.Fill;
            BuildGrid();

            layout.Controls.Add(left, 0, 0);
            layout.Controls.Add(_dgv, 1, 0);
            page.Controls.Add(layout);

            _txtFilter.TextChanged += delegate { _tagManager.Filter(_lbTags, _txtFilter.Text); };
            _lbTags.DoubleClick += delegate { AddSelectedTag(); };
            _lbTags.SelectedIndexChanged += delegate { UpdateButtons(); };

            return page;
        }

        private TabPage BuildDiagnosticsTab()
        {
            TabPage page = new TabPage("Диагностика");

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.ColumnCount = 1;
            layout.RowCount = 3;
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.WrapContents = false;
            buttons.Padding = new Padding(4);

            _btnWebOnly = MakeButton("Только Web", 110, 34);
            _btnWebOnly.Click += delegate { StartWebOnly(); };
            buttons.Controls.Add(_btnWebOnly);

            Button openBrowser = MakeButton("Открыть в браузере", 150, 34);
            openBrowser.Click += delegate { OpenInBrowser(); };
            buttons.Controls.Add(openBrowser);

            Button openWww = MakeButton("Папка wwwroot", 130, 34);
            openWww.Click += delegate { OpenFolder(Paths.WwwRoot); };
            SetTip(openWww, "Открывает проводник с файлами дашборда (index.html, editor.html, libs).\n" +
                            "Программа эти файлы не изменяет.");
            buttons.Controls.Add(openWww);

            Button openLog = MakeButton("Открыть лог", 120, 34);
            openLog.Click += delegate { OpenLogFile(); };
            SetTip(openLog, "Открывает файл opcwebserver.log в блокноте.");
            buttons.Controls.Add(openLog);

            Button clearLog = MakeButton("Очистить лог", 120, 34);
            clearLog.Click += delegate { ClearLogFiles(); };
            SetTip(clearLog, "Удаляет текущий лог и два архива. Сами настройки и дашборд не затрагиваются.");
            buttons.Controls.Add(clearLog);

            _chkVerbose = new CheckBox();
            _chkVerbose.Text = "Подробный лог (каждый опрос и HTTP-запрос)";
            _chkVerbose.AutoSize = true;
            _chkVerbose.Dock = DockStyle.Fill;
            _chkVerbose.CheckedChanged += delegate { Log.Verbose = _chkVerbose.Checked; };

            _txtLog = new TextBox();
            _txtLog.Dock = DockStyle.Fill;
            _txtLog.Multiline = true;
            _txtLog.ReadOnly = true;
            _txtLog.ScrollBars = ScrollBars.Both;
            _txtLog.WordWrap = false;
            _txtLog.BackColor = Color.White;
            _txtLog.Font = new Font("Consolas", 9f);

            layout.Controls.Add(buttons, 0, 0);
            layout.Controls.Add(_chkVerbose, 0, 1);
            layout.Controls.Add(_txtLog, 0, 2);
            page.Controls.Add(layout);

            return page;
        }

        private void SetTip(Control control, string text)
        {
            if (_tips != null && control != null) _tips.SetToolTip(control, text);
        }

        private void ClearLogFiles()
        {
            string ignored;
            while (_logQueue.TryDequeue(out ignored)) { }

            _txtLog.Clear();
            Log.Clear();
            Log.Info("Лог очищен пользователем.");
        }

        private static Button MakeButton(string text, int width, int height)
        {
            Button button = new Button();
            button.Text = text;
            button.Width = width;
            button.Height = height;
            button.Margin = new Padding(3);
            return button;
        }

        private static void AddRow(TableLayoutPanel grid, string label, Control control)
        {
            int row = grid.RowCount;
            grid.RowCount = row + 1;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            Label caption = new Label();
            caption.Text = label;
            caption.AutoSize = true;
            caption.Anchor = AnchorStyles.Left;
            caption.Margin = new Padding(0, 6, 6, 6);

            control.Anchor = AnchorStyles.Left;
            control.Margin = new Padding(0, 3, 0, 3);

            grid.Controls.Add(caption, 0, row);
            grid.Controls.Add(control, 1, row);
        }

        private void BuildGrid()
        {
            _dgv.AutoGenerateColumns = false;
            _dgv.AllowUserToAddRows = false;
            // Удаление только через контекстное меню/Delete: автоматическое удаление
            // строк само по себе вызывает RowsRemoved и путает перенумерацию.
            _dgv.AllowUserToDeleteRows = false;
            _dgv.RowHeadersVisible = false;
            _dgv.MultiSelect = false;
            _dgv.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _dgv.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _dgv.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;

            DataGridViewTextBoxColumn id = new DataGridViewTextBoxColumn();
            id.DataPropertyName = "Id";
            id.HeaderText = "Id";
            id.ReadOnly = true;
            id.FillWeight = 8;

            DataGridViewTextBoxColumn address = new DataGridViewTextBoxColumn();
            address.DataPropertyName = "Address";
            address.HeaderText = "Address";
            address.FillWeight = 40;

            DataGridViewComboBoxColumn type = new DataGridViewComboBoxColumn();
            type.DataPropertyName = "DataType";
            type.HeaderText = "DataType";
            type.Items.AddRange(new object[] { "float", "bool", "text" });
            type.FillWeight = 14;

            DataGridViewTextBoxColumn multiplier = new DataGridViewTextBoxColumn();
            multiplier.DataPropertyName = "Multiplier";
            multiplier.HeaderText = "Multiplier";
            multiplier.FillWeight = 12;

            DataGridViewTextBoxColumn offset = new DataGridViewTextBoxColumn();
            offset.DataPropertyName = "Offset";
            offset.HeaderText = "Offset";
            offset.FillWeight = 10;

            DataGridViewCheckBoxColumn invert = new DataGridViewCheckBoxColumn();
            invert.DataPropertyName = "Invert";
            invert.HeaderText = "Invert";
            invert.FillWeight = 9;

            DataGridViewCheckBoxColumn udp = new DataGridViewCheckBoxColumn();
            udp.DataPropertyName = "UdpSend";
            udp.HeaderText = "UDP";
            udp.FillWeight = 9;

            _dgv.Columns.AddRange(new DataGridViewColumn[] { id, address, type, multiplier, offset, invert, udp });
            _dgv.DataSource = _tagsBinding;

            _dgv.DataError += delegate(object sender, DataGridViewDataErrorEventArgs e)
            {
                Log.Warn("Некорректное значение в таблице тегов: " + (e.Exception == null ? "?" : e.Exception.Message));
                e.Cancel = true;
                e.ThrowException = false;
            };

            _dgv.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Delete || _dgv.IsCurrentCellInEditMode) return;
                DeleteSelectedTag();
                e.Handled = true;
            };

            // Без этого правый клик не меняет CurrentRow, и "Удалить строку"
            // удаляет не ту строку, на которую нажали.
            _dgv.CellMouseDown += delegate(object sender, DataGridViewCellMouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right || e.RowIndex < 0) return;
                int column = e.ColumnIndex >= 0 ? e.ColumnIndex : 0;
                _dgv.CurrentCell = _dgv.Rows[e.RowIndex].Cells[column];
            };

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Удалить строку", null, delegate { DeleteSelectedTag(); });
            _dgv.ContextMenuStrip = menu;
        }

        private void InitTray()
        {
            _tray = new TrayService(
                _config.OpcSettings.AppName,
                delegate { ToggleFromTray(); },
                delegate { ShowWindow(); },
                delegate { OpenLogFile(); },
                delegate { ExitApplication(); });
        }

        #endregion

        #region Жизненный цикл

        private void OnFormShown()
        {
            UpdateStatusUi();

            if (!_warningsShown && _startupWarnings != null && _startupWarnings.Count > 0)
            {
                _warningsShown = true;
                ShowWarnings(_startupWarnings);
            }

            Log.Info("Готово. Каталог данных: " + Paths.DataDir);
            Log.Info("Лог: " + Paths.LogPath);
            StartServer();
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (_exiting) return;

            if (e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.ApplicationExitCall)
            {
                e.Cancel = true;
                Hide();
            }
        }

        public void Shutdown()
        {
            _exiting = true;

            try { if (_uiTimer != null) _uiTimer.Stop(); }
            catch (Exception) { }

            try { if (_tagsApplyTimer != null) _tagsApplyTimer.Stop(); }
            catch (Exception) { }

            Log.LineWritten -= OnLogLine;
            try { _host.StateChanged -= OnHostStateChanged; }
            catch (Exception) { }

            try
            {
                Log.Info("Остановка программы...");
                _host.Dispose();
                Log.Info("Остановлено.");
            }
            catch (Exception ex)
            {
                Log.Error("Ошибка при остановке", ex);
            }

            try
            {
                if (_tray != null)
                {
                    _tray.Dispose();
                    _tray = null;
                }
            }
            catch (Exception) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Shutdown();
            base.Dispose(disposing);
        }

        private void ExitApplication()
        {
            _exiting = true;
            try { Close(); }
            catch (Exception) { }
            Application.Exit();
        }

        private void ShowWindow()
        {
            ShowFromTray();
        }

        /// <summary>Показать окно (вызывается из трея и из второго экземпляра программы).</summary>
        public void ShowFromTray()
        {
            if (!Visible) Show();
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        private void ToggleFromTray()
        {
            ServerState state = _host.State;
            if (state == ServerState.Running) StopServer();
            else if (state == ServerState.Stopped || state == ServerState.Faulted) StartServer();
        }

        #endregion

        #region Управление сервером

        private void StartServer()
        {
            if (_busy) return;

            ApplyUiToConfig();

            ServerState state = _host.State;
            if (state == ServerState.Running || state == ServerState.Starting) return;

            _host.Start(_config);
            _serviceSignature = ServiceSignature(_config);

            if (_host.State == ServerState.Faulted)
            {
                ShowError("Не удалось запустить: " + _host.LastError);
            }
            UpdateStatusUi();
        }

        private void StartWebOnly()
        {
            if (_busy) return;

            ApplyUiToConfig();

            ServerState state = _host.State;
            if (state == ServerState.Running || state == ServerState.Starting) return;

            _host.StartWebOnly(_config);
            _serviceSignature = ServiceSignature(_config);

            if (_host.State == ServerState.Faulted)
            {
                ShowError("Не удалось запустить веб-часть: " + _host.LastError);
            }
            UpdateStatusUi();
        }

        private void StopServer()
        {
            if (_busy) return;
            if (_host.State == ServerState.Stopped) return;

            RunBackground("Остановка...", delegate { _host.Stop(); }, null);
        }

        private void SaveAndApply()
        {
            if (_busy)
            {
                ShowInfo("Дождитесь завершения текущей операции и нажмите «Сохранить» ещё раз.");
                return;
            }

            string newPassword = (_txtEditorPassword.Text ?? "").Trim();
            if (newPassword.Length > 0 && newPassword.Length < 4)
            {
                ShowInfo("Пароль редактора слишком короткий: минимум 4 символа.");
                return;
            }
            if (newPassword.Length > 0)
            {
                _config.WebSettings.EditorPasswordHash = AuthService.CreateHash(newPassword);
                _txtEditorPassword.Text = "";
                Log.Info("Пароль редактора изменён.");
            }

            ApplyUiToConfig();

            // Для сетевых настроек нужен перезапуск; теги применяются на лету.
            bool needRestart = _host.State == ServerState.Running &&
                               ServiceSignature(_config) != _serviceSignature;

            int tagsBeforeSave = _config.Tags.Count;

            List<string> warnings;
            try
            {
                warnings = ConfigService.Save(_config);
            }
            catch (Exception ex)
            {
                ShowError("Не удалось сохранить настройки: " + ex.Message);
                return;
            }

            ShowWarnings(warnings);

            // Normalize при сохранении может убрать пустые/дублирующиеся теги —
            // показываем то, что реально записалось.
            if (_config.Tags.Count != tagsBeforeSave) ReloadTagGrid(-1);
            _serviceSignature = ServiceSignature(_config);
            MarkSaved();

            Log.Info("Настройки сохранены: " + Paths.ConfigPath + " (тегов: " + _config.Tags.Count + ")");

            if (_host.State == ServerState.Running)
            {
                if (needRestart)
                {
                    RunBackground("Применение настроек...", delegate { _host.Restart(_config); }, null);
                }
                else
                {
                    if (_tagsApplyTimer != null) _tagsApplyTimer.Stop();
                    ApplyTagsLive();
                }
            }
            else
            {
                UpdateStatusUi();
            }
        }

        private void ImportSettings()
        {
            if (_busy) return;

            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "Импорт настроек";
                dialog.Filter = "JSON (*.json)|*.json|Все файлы (*.*)|*.*";
                dialog.InitialDirectory = Paths.DataDir;

                if (dialog.ShowDialog(this) != DialogResult.OK) return;

                ConfigService.LoadResult result = ConfigService.LoadFromFile(dialog.FileName);

                if (!result.Loaded)
                {
                    // Импорт не удался: НЕ сохраняем значения по умолчанию поверх
                    // рабочего конфига, иначе пользователь потеряет настройки.
                    ShowWarnings(result.Warnings);
                    ShowError("Файл не импортирован: не удалось прочитать настройки.\n" +
                              "Текущие настройки не изменены.");
                    return;
                }

                _config = result.Config;
                UpdateUiFromConfig();
                Text = _config.OpcSettings.AppName + " — OPCWebServer";

                try
                {
                    ConfigService.Save(_config);
                }
                catch (Exception ex)
                {
                    ShowError("Настройки загружены, но сохранить их не удалось: " + ex.Message);
                }

                ShowWarnings(result.Warnings);

                if (_host.State == ServerState.Running)
                {
                    RunBackground("Применение настроек...", delegate { _host.Restart(_config); }, null);
                }
                else
                {
                    UpdateStatusUi();
                }

                Log.Info("Настройки импортированы: " + Path.GetFileName(dialog.FileName));
            }
        }

        private void RunBackground(string busyText, Action work, Action onDone)
        {
            if (_busy) return;

            _busy = true;
            _busyText = busyText;
            Cursor = Cursors.WaitCursor;
            UpdateStatusUi();

            ThreadPool.QueueUserWorkItem(delegate
            {
                Exception failure = null;
                try
                {
                    if (work != null) work();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        _busy = false;
                        _busyText = null;
                        Cursor = Cursors.Default;

                        try
                        {
                            if (failure != null)
                            {
                                Log.Error("Операция не выполнена: " + failure.Message, failure);
                                ShowError(failure.Message);
                            }
                            if (onDone != null) onDone();
                        }
                        finally
                        {
                            UpdateStatusUi();
                        }
                    }));
                }
                catch (Exception)
                {
                    // окно уже закрыто — ничего делать не нужно
                }
            });
        }

        #endregion

        #region Работа с тегами

        private void RefreshTagList()
        {
            if (_browseRunning || _busy) return;

            string serverId = (_txtOpcServer.Text ?? "").Trim();
            if (serverId.Length == 0)
            {
                ShowInfo("Укажите OPC Server ID.");
                return;
            }

            _browseRunning = true;
            _browseCancel = false;
            _lblBrowse.Text = "Поиск тегов на сервере...";
            UpdateButtons();

            // Часть OPC-серверов не поддерживает второе подключение, поэтому
            // на время обхода останавливаем сбор и затем запускаем его обратно.
            bool wasRunning = _host.State == ServerState.Running;

            Thread thread = new Thread(delegate()
            {
                if (wasRunning)
                {
                    try { _host.Stop(); }
                    catch (Exception ex) { Log.Warn("Не удалось приостановить сбор перед обходом: " + ex.Message); }
                }

                OpcBrowser.BrowseResult result = OpcBrowser.BrowseTags(
                    serverId, 50000, 16, delegate { return _browseCancel; }, 120000);

                bool restartFailed = false;
                if (wasRunning)
                {
                    try
                    {
                        _host.Start(_config);
                        if (_host.State == ServerState.Faulted) restartFailed = true;
                    }
                    catch (Exception ex)
                    {
                        restartFailed = true;
                        Log.Error("Не удалось возобновить сбор после обхода тегов", ex);
                    }
                }

                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        _browseRunning = false;
                        _lblBrowse.Text = "";

                        if (restartFailed)
                        {
                            ShowError("Обход выполнен, но сбор данных не возобновился: " + _host.LastError);
                        }
                        else if (wasRunning)
                        {
                            Log.Info("Сбор данных возобновлён.");
                        }

                        if (result.TimedOut)
                        {
                            Log.Warn("Обход тегов: " + result.Error);
                            ShowInfo(result.Error + Environment.NewLine +
                                     "Сервер может быть занят или недоступен.");
                        }
                        else if (!string.IsNullOrEmpty(result.Error))
                        {
                            Log.Error("Обход тегов: " + result.Error);
                            ShowError("Не удалось получить теги: " + result.Error);
                        }
                        else if (result.Canceled)
                        {
                            Log.Info("Обход тегов отменён.");
                        }
                        else
                        {
                            _tagManager.SetServerTags(result.Tags);
                            _tagManager.Filter(_lbTags, _txtFilter.Text);
                            Log.Info("Найдено тегов: " + result.Tags.Count);
                            if (result.Errors.Count > 0)
                            {
                                Log.Warn("Ошибок при обходе: " + result.Errors.Count + ", первая: " + result.Errors[0]);
                            }
                        }

                        UpdateButtons();
                    }));
                }
                catch (Exception)
                {
                    // форма закрыта
                }
            });

            thread.IsBackground = true;
            thread.Name = "TagBrowse";
            thread.Start();
        }

        private void BrowseServers()
        {
            if (_busy) return;

            List<string> found = null;
            string error = null;

            RunBackground("Поиск OPC серверов...",
                delegate { found = OpcBrowser.GetLocalServers(10000, out error); },
                delegate { ShowServerPicker(found, error); });
        }

        private void ShowServerPicker(List<string> servers, string error)
        {
            if (!string.IsNullOrEmpty(error))
            {
                ShowInfo("Не удалось получить список серверов: " + error);
                return;
            }
            if (servers == null || servers.Count == 0)
            {
                ShowInfo("Локальные OPC DA серверы не найдены.");
                return;
            }

            using (Form dialog = new Form())
            {
                dialog.Text = "Выбор OPC сервера";
                dialog.Size = new Size(420, 420);
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.MinimizeBox = false;
                dialog.MaximizeBox = false;
                dialog.FormBorderStyle = FormBorderStyle.SizableToolWindow;

                ListBox list = new ListBox();
                list.Dock = DockStyle.Fill;
                list.DoubleClick += delegate { dialog.DialogResult = DialogResult.OK; };
                for (int i = 0; i < servers.Count; i++) list.Items.Add(servers[i]);
                if (list.Items.Count > 0) list.SelectedIndex = 0;

                Button ok = new Button();
                ok.Text = "OK";
                ok.Dock = DockStyle.Bottom;
                ok.Height = 34;
                ok.Click += delegate { dialog.DialogResult = DialogResult.OK; };

                dialog.Controls.Add(list);
                dialog.Controls.Add(ok);
                dialog.AcceptButton = ok;

                if (dialog.ShowDialog(this) == DialogResult.OK && list.SelectedItem != null)
                {
                    _txtOpcServer.Text = list.SelectedItem.ToString();
                }
            }
        }

        private void AddSelectedTag()
        {
            if (_lbTags.SelectedItem == null) return;

            string address = _lbTags.SelectedItem.ToString();
            if (!_tagManager.AddTag(address))
            {
                Log.Debug("Тег уже есть в списке: " + address);
                return;
            }

            ReloadTagGrid(_config.Tags.Count - 1);
            ScheduleTagsApply();
            MarkDirty();

            Log.Info("Тег добавлен: " + address + " (всего: " + _config.Tags.Count + ")");
        }

        private void DeleteSelectedTag()
        {
            if (_dgv.CurrentCell == null || _dgv.CurrentCell.RowIndex < 0) return;

            int index = _dgv.CurrentCell.RowIndex;
            if (index >= _config.Tags.Count) return;

            string removed = _config.Tags[index].Address;
            _tagManager.RemoveAt(index);

            int next = index;
            if (next >= _config.Tags.Count) next = _config.Tags.Count - 1;
            ReloadTagGrid(next);

            ScheduleTagsApply();
            MarkDirty();

            Log.Info("Тег удалён: " + removed + " (всего: " + _config.Tags.Count + ")");
        }

        /// <summary>Применяет список тегов к работающему опросу без перезапуска сервера.</summary>
        private void ApplyTagsLive()
        {
            if (_host.State != ServerState.Running) return;

            try
            {
                _host.UpdateTags(_config.Tags);
            }
            catch (Exception ex)
            {
                Log.Warn("Не удалось применить изменения тегов: " + ex.Message);
            }
        }

        private void ScheduleTagsApply()
        {
            if (_tagsApplyTimer == null) return;
            _tagsApplyTimer.Stop();
            if (_host.State == ServerState.Running) _tagsApplyTimer.Start();
        }

        private void MarkDirty()
        {
            if (_loadingUi || _lblSaved == null) return;

            _lblSaved.Text = "Есть несохранённые изменения";
            _lblSaved.ForeColor = Color.DarkOrange;
        }

        private void MarkSaved()
        {
            if (_lblSaved == null) return;

            _lblSaved.Text = "Сохранено: " + DateTime.Now.ToString("HH:mm:ss") +
                             ", тегов: " + _config.Tags.Count;
            _lblSaved.ForeColor = Color.FromArgb(0, 120, 0);
        }

        /// <summary>Настройки, для применения которых нужен перезапуск сервера.</summary>
        private static string ServiceSignature(AppConfig config)
        {
            return string.Join("|", new string[]
            {
                config.OpcSettings.ServerId ?? "",
                config.OpcSettings.RefreshRateMs.ToString(),
                config.WebSettings.Enabled.ToString(),
                config.WebSettings.Port.ToString(),
                config.WebSettings.BindHost ?? "",
                config.WebSettings.EditorPasswordHash ?? "",
                config.UdpSettings.Enabled.ToString(),
                config.UdpSettings.RemoteIp ?? "",
                config.UdpSettings.RemotePort.ToString()
            });
        }

        #endregion

        #region Состояние UI

        private void OnUiTick()
        {
            DrainLog();
            UpdateStatusUi();
        }

        private void OnHostStateChanged()
        {
            // Обновление UI делает таймер; здесь только отметка в подробном логе,
            // чтобы не дёргать BeginInvoke из потока OPC.
            Log.Debug("Состояние изменено: " + _host.State);
        }

        private void OnLogLine(string line)
        {
            _logQueue.Enqueue(line);
        }

        private void DrainLog()
        {
            if (_logQueue.IsEmpty) return;

            StringBuilder builder = new StringBuilder();
            string line;
            int count = 0;

            while (count < 200 && _logQueue.TryDequeue(out line))
            {
                builder.AppendLine(line);
                count++;
            }

            if (count == 0) return;

            _txtLog.AppendText(builder.ToString());

            if (_txtLog.TextLength > 200000)
            {
                string[] recent = Log.GetRecent();
                int start = Math.Max(0, recent.Length - 300);
                StringBuilder tail = new StringBuilder();
                for (int i = start; i < recent.Length; i++) tail.AppendLine(recent[i]);
                _txtLog.Text = tail.ToString();
            }
        }

        private void UpdateStatusUi()
        {
            ServerState state = _host.State;

            string header;
            Color color;

            switch (state)
            {
                case ServerState.Running:
                    header = "Работает";
                    color = Color.FromArgb(0, 120, 0);
                    break;
                case ServerState.Starting:
                    header = "Запуск...";
                    color = Color.DarkOrange;
                    break;
                case ServerState.Stopping:
                    header = "Остановка...";
                    color = Color.DarkOrange;
                    break;
                case ServerState.Faulted:
                    header = "Ошибка";
                    color = Color.Firebrick;
                    break;
                default:
                    header = "Остановлено";
                    color = Color.DimGray;
                    break;
            }

            if (_busy && !string.IsNullOrEmpty(_busyText)) header = _busyText;

            if (_lblState != null)
            {
                _lblState.Text = header;
                _lblState.ForeColor = color;
            }

            string detail = BuildDetail(state);
            if (_lblHealth != null) _lblHealth.Text = detail;

            if (_lblEndpoints != null)
            {
                StringBuilder endpoints = new StringBuilder();
                endpoints.Append(_host.WebListening
                    ? "HTTP :" + _config.WebSettings.Port
                    : "HTTP выкл");
                endpoints.Append("   UDP ");
                endpoints.Append(_config.UdpSettings.Enabled
                    ? _config.UdpSettings.RemoteIp + ":" + _config.UdpSettings.RemotePort
                    : "выкл");
                _lblEndpoints.Text = endpoints.ToString();
            }

            if (_tray != null)
            {
                _tray.SetTitle(_config.OpcSettings.AppName);

                string status = _host.State == ServerState.Faulted && !string.IsNullOrEmpty(_host.LastError)
                    ? header + ": " + _host.LastError
                    : detail;

                _tray.Update(state, _config.OpcSettings.AppName + " — " + header, status);
            }

            UpdateButtons();
        }

        private string BuildDetail(ServerState state)
        {
            if (state == ServerState.Faulted) return _host.LastError;

            if (state != ServerState.Running) return "—";

            StringBuilder text = new StringBuilder();
            text.Append(_host.OpcConnected ? "OPC: подключён" : "OPC: нет связи");
            text.Append("   тегов: ").Append(_host.TagCount);
            text.Append("   обновлений: ").Append(_host.Updates);

            DateTime last = _host.LastUpdateUtc;
            text.Append("   ");
            text.Append(last == DateTime.MinValue ? "данных ещё нет" : FormatAge(DateTime.UtcNow - last));

            return text.ToString();
        }

        private static string FormatAge(TimeSpan age)
        {
            if (age.TotalSeconds < 0) age = TimeSpan.Zero;
            if (age.TotalSeconds < 2) return "данные свежие";
            if (age.TotalSeconds < 60) return "данные " + ((int)age.TotalSeconds) + " с назад";
            if (age.TotalMinutes < 60) return "данные " + ((int)age.TotalMinutes) + " мин назад";
            return "данные " + ((int)age.TotalHours) + " ч назад";
        }

        private void UpdateButtons()
        {
            ServerState state = _host.State;
            bool stopped = state == ServerState.Stopped || state == ServerState.Faulted;

            if (_btnStart != null) _btnStart.Enabled = !_busy && !_browseRunning && stopped;
            if (_btnStop != null) _btnStop.Enabled = !_busy && !_browseRunning && state == ServerState.Running;
            if (_btnSave != null) _btnSave.Enabled = !_busy && !_browseRunning;
            if (_btnLoad != null) _btnLoad.Enabled = !_busy && !_browseRunning;
            if (_btnWebOnly != null) _btnWebOnly.Enabled = !_busy && stopped;
            if (_btnRefreshTags != null) _btnRefreshTags.Enabled = !_busy && !_browseRunning;
            if (_btnBrowseServers != null) _btnBrowseServers.Enabled = !_busy;
            if (_btnAddTag != null) _btnAddTag.Enabled = _lbTags != null && _lbTags.SelectedItem != null;

            if (_btnStart != null) _btnStart.BackColor = stopped ? Color.LightGreen : Color.Gainsboro;
            if (_btnStop != null) _btnStop.BackColor = state == ServerState.Running ? Color.LightCoral : Color.Gainsboro;
        }

        private void ApplyUiToConfig()
        {
            try
            {
                if (_dgv != null && _dgv.IsCurrentCellInEditMode) _dgv.EndEdit();
                if (_tagsBinding != null) _tagsBinding.EndEdit();
            }
            catch (Exception ex)
            {
                // Незавершённое редактирование ячейки не должно отменять сохранение.
                Log.Warn("Не удалось завершить редактирование ячейки: " + ex.Message);
            }

            _config.OpcSettings.AppName = (_txtAppName.Text ?? "").Trim();
            _config.OpcSettings.ServerId = (_txtOpcServer.Text ?? "").Trim();
            _config.OpcSettings.RefreshRateMs = (int)_numRefresh.Value;

            _config.WebSettings.Port = (int)_numPort.Value;
            _config.WebSettings.Enabled = _cbWeb.Checked;
            _config.WebSettings.BindHost = (_txtBindHost.Text ?? "").Trim();

            _config.UdpSettings.RemoteIp = (_txtUdpIp.Text ?? "").Trim();
            _config.UdpSettings.RemotePort = (int)_numUdpPort.Value;
            _config.UdpSettings.Enabled = _cbUdp.Checked;
        }

        private void UpdateUiFromConfig()
        {
            _loadingUi = true;
            try
            {
                _txtAppName.Text = _config.OpcSettings.AppName;
                _txtOpcServer.Text = _config.OpcSettings.ServerId;
                _numRefresh.Value = Clamp(_config.OpcSettings.RefreshRateMs, _numRefresh.Minimum, _numRefresh.Maximum);

                _numPort.Value = Clamp(_config.WebSettings.Port, _numPort.Minimum, _numPort.Maximum);
                _cbWeb.Checked = _config.WebSettings.Enabled;
                _txtBindHost.Text = _config.WebSettings.BindHost;

                _txtUdpIp.Text = _config.UdpSettings.RemoteIp;
                _numUdpPort.Value = Clamp(_config.UdpSettings.RemotePort, _numUdpPort.Minimum, _numUdpPort.Maximum);
                _cbUdp.Checked = _config.UdpSettings.Enabled;

                if (_txtEditorPassword != null) _txtEditorPassword.Text = "";
            }
            finally
            {
                _loadingUi = false;
            }

            ReloadTagGrid(-1);
        }

        /// <summary>
        /// Пересобирает таблицу тегов из списка целиком. Никаких ResetBindings
        /// и частичных уведомлений: экран всегда ровно то, что лежит в config.Tags.
        /// </summary>
        private void ReloadTagGrid(int selectRow)
        {
            try
            {
                if (_dgv.IsCurrentCellInEditMode) _dgv.EndEdit();
            }
            catch (Exception)
            {
            }

            bool previous = _loadingUi;
            _loadingUi = true;
            try
            {
                _dgv.DataSource = null;
                _tagsBinding.DataSource = null;

                _tagManager.UpdateReferences(_config.Tags);
                _tagManager.Renumber();

                _tagsBinding.DataSource = _config.Tags;
                _dgv.DataSource = _tagsBinding;
            }
            finally
            {
                _loadingUi = previous;
            }

            if (selectRow >= 0 && selectRow < _dgv.Rows.Count)
            {
                _dgv.CurrentCell = _dgv.Rows[selectRow].Cells[0];
            }

            UpdateButtons();
        }

        private static decimal Clamp(int value, decimal min, decimal max)
        {
            decimal result = value;
            if (result < min) result = min;
            if (result > max) result = max;
            return result;
        }

        #endregion

        #region Вспомогательные действия

        private void OpenInBrowser()
        {
            try
            {
                string host = _config.WebSettings.BindHost;
                if (string.IsNullOrEmpty(host) || host == "*" || host == "+") host = "127.0.0.1";

                string url = "http://" + host + ":" + _config.WebSettings.Port + "/index.html";
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowError("Не удалось открыть браузер: " + ex.Message);
            }
        }

        private void OpenFolder(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return;
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowError("Не удалось открыть папку: " + ex.Message);
            }
        }

        private void OpenLogFile()
        {
            try
            {
                if (!File.Exists(Paths.LogPath))
                {
                    ShowInfo("Файл лога пока пуст.");
                    return;
                }
                Process.Start("notepad.exe", "\"" + Paths.LogPath + "\"");
            }
            catch (Exception ex)
            {
                ShowError("Не удалось открыть лог: " + ex.Message);
            }
        }

        private void ShowWarnings(List<string> warnings)
        {
            if (warnings == null || warnings.Count == 0) return;

            for (int i = 0; i < warnings.Count; i++) Log.Warn("Настройки: " + warnings[i]);

            StringBuilder text = new StringBuilder();
            int shown = Math.Min(warnings.Count, 8);
            for (int i = 0; i < shown; i++) text.AppendLine("• " + warnings[i]);
            if (warnings.Count > shown) text.AppendLine("... и ещё " + (warnings.Count - shown));

            MessageBox.Show(this, text.ToString(), "Предупреждения", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void ShowError(string message)
        {
            Log.Error("Ошибка: " + message);
            MessageBox.Show(this, message, "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void ShowInfo(string message)
        {
            MessageBox.Show(this, message, "Сообщение", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        #endregion
    }
}
