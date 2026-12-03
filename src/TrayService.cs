using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OPCWebServer
{
    /// <summary>
    /// Иконка в системном трее. Показывает реальное состояние (работает /
    /// остановлено / ошибка) цветной точкой поверх иконки программы.
    /// </summary>
    public sealed class TrayService : IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);

        private readonly Action _onToggle;
        private readonly Action _onShow;
        private readonly Action _onOpenLogs;
        private readonly Action _onExit;

        private NotifyIcon _notifyIcon;
        private ToolStripMenuItem _titleItem;
        private ToolStripMenuItem _statusItem;
        private ToolStripMenuItem _toggleItem;
        private ServerState _lastState = (ServerState)(-1);
        private string _lastDetail;
        private string _lastTooltip;

        private IntPtr _greenHandle;
        private IntPtr _grayHandle;
        private IntPtr _redHandle;
        private Icon _greenIcon;
        private Icon _grayIcon;
        private Icon _redIcon;
        private bool _disposed;

        public TrayService(string appName, Action onToggle, Action onShow, Action onOpenLogs, Action onExit)
        {
            _onToggle = onToggle;
            _onShow = onShow;
            _onOpenLogs = onOpenLogs;
            _onExit = onExit;

            Icon appIcon = LoadAppIcon();

            _greenIcon = CreateStatusIcon(appIcon, Color.FromArgb(46, 160, 67), out _greenHandle);
            _grayIcon = CreateStatusIcon(appIcon, Color.FromArgb(130, 130, 130), out _grayHandle);
            _redIcon = CreateStatusIcon(appIcon, Color.FromArgb(200, 60, 50), out _redHandle);

            ContextMenuStrip menu = new ContextMenuStrip();

            _titleItem = new ToolStripMenuItem(appName);
            _titleItem.Enabled = false;
            _titleItem.Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold);
            menu.Items.Add(_titleItem);

            _statusItem = new ToolStripMenuItem("Остановлено");
            _statusItem.Enabled = false;
            menu.Items.Add(_statusItem);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Показать окно", null, delegate { Invoke(_onShow); });

            _toggleItem = new ToolStripMenuItem("Старт");
            _toggleItem.Click += delegate { Invoke(_onToggle); };
            menu.Items.Add(_toggleItem);

            menu.Items.Add("Открыть лог", null, delegate { Invoke(_onOpenLogs); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выход", null, delegate { Invoke(_onExit); });

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = _grayIcon;
            _notifyIcon.ContextMenuStrip = menu;
            _notifyIcon.Visible = true;
            _notifyIcon.Text = appName;
            _notifyIcon.DoubleClick += delegate { Invoke(_onShow); };
        }

        public void Update(ServerState state, string tooltip, string detail)
        {
            if (_disposed || _notifyIcon == null) return;

            // Обновляем только то, что реально изменилось: NotifyIcon дорого
            // дёргать 2 раза в секунду на слабой машине.
            if (_lastState != state)
            {
                _lastState = state;

                switch (state)
                {
                    case ServerState.Running:
                        _notifyIcon.Icon = _greenIcon;
                        _toggleItem.Text = "Стоп";
                        break;
                    case ServerState.Faulted:
                        _notifyIcon.Icon = _redIcon;
                        _toggleItem.Text = "Старт";
                        break;
                    default:
                        _notifyIcon.Icon = _grayIcon;
                        _toggleItem.Text = "Старт";
                        break;
                }
            }

            if (!string.Equals(_lastDetail, detail, StringComparison.Ordinal))
            {
                _lastDetail = detail;
                _statusItem.Text = Truncate(detail, 60);
            }

            if (!string.Equals(_lastTooltip, tooltip, StringComparison.Ordinal))
            {
                _lastTooltip = tooltip;
                _notifyIcon.Text = Truncate(tooltip, 63); // ограничение NotifyIcon в .NET Framework
            }
        }

        /// <summary>Обновляет подпись в меню (например, после импорта настроек).</summary>
        public void SetTitle(string title)
        {
            if (_disposed || _titleItem == null) return;
            _titleItem.Text = string.IsNullOrEmpty(title) ? "OPCWebServer" : title;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }

            DisposeIcon(ref _greenIcon, ref _greenHandle);
            DisposeIcon(ref _grayIcon, ref _grayHandle);
            DisposeIcon(ref _redIcon, ref _redHandle);
        }

        private static void DisposeIcon(ref Icon icon, ref IntPtr handle)
        {
            if (icon != null)
            {
                icon.Dispose();
                icon = null;
            }
            if (handle != IntPtr.Zero)
            {
                DestroyIcon(handle);
                handle = IntPtr.Zero;
            }
        }

        private static void Invoke(Action action)
        {
            if (action == null) return;
            try { action(); }
            catch (Exception ex) { Log.Error("Ошибка действия трея", ex); }
        }

        private static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (text.Length <= max) return text;
            return text.Substring(0, max - 1) + "…";
        }

        private static Icon LoadAppIcon()
        {
            try
            {
                Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (icon != null) return icon;
            }
            catch (Exception) { }
            return SystemIcons.Application;
        }

        private static Icon CreateStatusIcon(Icon baseIcon, Color color, out IntPtr handle)
        {
            const int size = 32;
            handle = IntPtr.Zero;

            try
            {
                using (Bitmap bitmap = new Bitmap(size, size))
                {
                    using (Graphics graphics = Graphics.FromImage(bitmap))
                    {
                        graphics.SmoothingMode = SmoothingMode.AntiAlias;
                        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        graphics.Clear(Color.Transparent);

                        if (baseIcon != null)
                        {
                            Rectangle target = new Rectangle(0, 0, size, size);
                            try { graphics.DrawIcon(baseIcon, target); }
                            catch (Exception) { }
                        }

                        Rectangle dot = new Rectangle(size - 14, size - 14, 13, 13);
                        using (SolidBrush brush = new SolidBrush(color))
                        {
                            graphics.FillEllipse(brush, dot);
                        }
                        using (Pen border = new Pen(Color.White, 2.5f))
                        {
                            graphics.DrawEllipse(border, dot);
                        }
                    }

                    handle = bitmap.GetHicon();
                    return Icon.FromHandle(handle);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Не удалось создать иконку состояния: " + ex.Message);
                return SystemIcons.Application;
            }
        }
    }
}
