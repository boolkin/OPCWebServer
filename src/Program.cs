using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OPCWebServer
{
    internal static class Program
    {
        private static Mutex _instanceMutex;
        private static EventWaitHandle _showEvent;
        private static MainForm _form;
        private static int _crashMessageShown;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main(string[] args)
        {
            Paths.Init();
            Log.Init(Paths.LogPath);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            try { SetProcessDPIAware(); }
            catch (Exception) { }

            HookGlobalHandlers();

            Log.Info("=== Запуск OPCWebServer ===");
            Log.Info("exe: " + Application.ExecutablePath);
            Log.Info("OS: " + Environment.OSVersion + ", процесс: " + (Environment.Is64BitProcess ? "64" : "32") + "-бит, CLR " + Environment.Version);
            Log.Info("Каталог данных: " + Paths.DataDir);

            if (!EnsureSingleInstance())
            {
                Log.Info("Программа уже запущена — показано окно существующего экземпляра.");
                return;
            }

            StartShowListener();

            try
            {
                _form = new MainForm();
                Application.ApplicationExit += delegate
                {
                    try { _form.Shutdown(); }
                    catch (Exception ex) { Log.Error("Ошибка при выходе", ex); }
                };

                Application.Run(_form);
            }
            catch (Exception ex)
            {
                Log.Error("Фатальная ошибка приложения", ex);
                ShowCrashMessage(ex);
            }
            finally
            {
                if (_form != null)
                {
                    try { _form.Shutdown(); }
                    catch (Exception) { }
                }

                ReleaseInstance();
                Log.Info("=== Выход ===");
            }
        }

        private static void HookGlobalHandlers()
        {
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                Log.Error("Необработанная ошибка в UI-потоке", e.Exception);
                ShowCrashMessage(e.Exception);
            };

            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                Log.Error("Необработанная ошибка домена приложения", e.ExceptionObject as Exception);
            };

            TaskScheduler.UnobservedTaskException += delegate(object sender, UnobservedTaskExceptionEventArgs e)
            {
                Log.Error("Необработанная ошибка фоновой задачи", e.Exception);
                e.SetObserved();
            };
        }

        /// <summary>Не даём запустить второй экземпляр: иначе два OPC-клиента и конфликт порта.</summary>
        private static bool EnsureSingleInstance()
        {
            string key = InstanceKey(Paths.ExeDir);
            string mutexName = "Local\\OPCWebServer_" + key;
            string eventName = "Local\\OPCWebServer_Show_" + key;

            bool created;
            try
            {
                _instanceMutex = new Mutex(true, mutexName, out created);
            }
            catch (Exception ex)
            {
                Log.Warn("Не удалось создать мьютекс единственного экземпляра: " + ex.Message);
                return true;
            }

            if (created)
            {
                try { _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName); }
                catch (Exception ex) { Log.Warn("Не удалось создать событие показа окна: " + ex.Message); }
                return true;
            }

            // Второй экземпляр: просим первый показать окно.
            try
            {
                using (EventWaitHandle signal = EventWaitHandle.OpenExisting(eventName))
                {
                    signal.Set();
                }
            }
            catch (Exception) { }

            return false;
        }

        private static void StartShowListener()
        {
            if (_showEvent == null) return;

            Thread thread = new Thread(delegate()
            {
                while (true)
                {
                    try
                    {
                        if (!_showEvent.WaitOne(1000)) continue;

                        MainForm form = _form;
                        if (form == null || form.IsDisposed) continue;

                        try
                        {
                            form.BeginInvoke(new Action(delegate { form.ShowFromTray(); }));
                        }
                        catch (Exception) { }
                    }
                    catch (Exception)
                    {
                        break;
                    }
                }
            });

            thread.IsBackground = true;
            thread.Name = "ShowWindowListener";
            thread.Start();
        }

        private static void ReleaseInstance()
        {
            try
            {
                if (_showEvent != null) { _showEvent.Close(); _showEvent = null; }
            }
            catch (Exception) { }

            try
            {
                if (_instanceMutex != null)
                {
                    _instanceMutex.ReleaseMutex();
                    _instanceMutex.Close();
                    _instanceMutex = null;
                }
            }
            catch (Exception) { }
        }

        private static string InstanceKey(string path)
        {
            StringBuilder builder = new StringBuilder(96);
            for (int i = 0; i < path.Length && builder.Length < 80; i++)
            {
                char c = path[i];
                builder.Append(char.IsLetterOrDigit(c) ? c : '_');
            }
            return builder.ToString().ToLower(CultureInfo.InvariantCulture);
        }

        private static void ShowCrashMessage(Exception exception)
        {
            if (Interlocked.Exchange(ref _crashMessageShown, 1) != 0) return;

            try
            {
                string text = (exception == null ? "Неизвестная ошибка." : exception.Message) +
                              Environment.NewLine + Environment.NewLine +
                              "Подробности записаны в лог:" + Environment.NewLine + Paths.LogPath;
                MessageBox.Show(text, "OPCWebServer — ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception) { }
        }
    }
}
