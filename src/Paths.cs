using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace OPCWebServer
{
    /// <summary>
    /// Единая точка определения каталогов и безопасной записи файлов.
    ///
    /// Раньше config.json и dashboard.json писались рядом с exe. Если программа
    /// установлена в Program Files, запись падала с UnauthorizedAccessException
    /// (и пользователь об этом не узнавал). Теперь:
    ///   1) если каталог программы доступен для записи — пишем туда (portable-режим);
    ///   2) иначе — %ProgramData%\OPCWebServer;
    ///   3) иначе — %LOCALAPPDATA%\OPCWebServer.
    /// </summary>
    public static class Paths
    {
        private static string _exeDir;
        private static string _dataDir;
        private static string _configPath;
        private static string _dashboardPath;
        private static string _logPath;
        private static string _wwwRoot;

        public static string ExeDir { get { return _exeDir; } }
        public static string DataDir { get { return _dataDir; } }
        public static string ConfigPath { get { return _configPath; } }
        public static string DashboardPath { get { return _dashboardPath; } }
        public static string LogPath { get { return _logPath; } }

        /// <summary>Сколько последних версий каждого файла хранить.</summary>
        public const int MaxBackups = 20;

        /// <summary>Резервные копии config.json и dashboard.json.</summary>
        public static string BackupDir { get { return Path.Combine(_dataDir, "backups"); } }
        public static string WwwRoot { get { return _wwwRoot; } }

        public static void Init()
        {
            _exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            _wwwRoot = Path.Combine(_exeDir, "wwwroot");

            _dataDir = ChooseDataDir();
            _configPath = Path.Combine(_dataDir, "config.json");
            _logPath = Path.Combine(_dataDir, "logs", "opcwebserver.log");

            // Дашборд — рядом с фронтом, в wwwroot. Если каталог статики
            // доступен только для чтения (Program Files), уходим в каталог данных.
            _dashboardPath = Path.Combine(_wwwRoot, "dashboard.json");
            if (!IsWritable(_wwwRoot))
            {
                _dashboardPath = Path.Combine(_dataDir, "dashboard.json");
                Log.Warn("wwwroot недоступен для записи — dashboard.json будет храниться в " + _dataDir);
            }

            MigrateLegacyFile("config.json", _configPath);
            EnsureDashboard();
        }

        public static string BackupDashboard()
        {
            return BackupFile(_dashboardPath, "dashboard");
        }

        public static string BackupConfig()
        {
            return BackupFile(_configPath, "config");
        }

        /// <summary>
        /// Копирует файл в backups\имя-ГГГГММДД-ЧЧММСС.json.
        /// Возвращает имя копии или null, если копировать было нечего.
        /// </summary>
        private static string BackupFile(string source, string prefix)
        {
            try
            {
                if (string.IsNullOrEmpty(source) || !File.Exists(source)) return null;

                Directory.CreateDirectory(BackupDir);

                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string target = Path.Combine(BackupDir, prefix + "-" + stamp + ".json");

                int suffix = 1;
                while (File.Exists(target))
                {
                    target = Path.Combine(BackupDir, prefix + "-" + stamp + "-" +
                                          suffix.ToString(CultureInfo.InvariantCulture) + ".json");
                    suffix++;
                }

                File.Copy(source, target);
                PruneBackups(prefix);
                return Path.GetFileName(target);
            }
            catch (Exception ex)
            {
                Log.Warn("Не удалось сохранить резервную копию (" + prefix + "): " + ex.Message);
                return null;
            }
        }

        private static void PruneBackups(string prefix)
        {
            try
            {
                string[] files = Directory.GetFiles(BackupDir, prefix + "-*.json");
                if (files.Length <= MaxBackups) return;

                Array.Sort(files, StringComparer.OrdinalIgnoreCase);

                int remove = files.Length - MaxBackups;
                for (int i = 0; i < remove; i++)
                {
                    try { File.Delete(files[i]); }
                    catch (Exception) { }
                }
            }
            catch (Exception)
            {
                // чистка не критична
            }
        }

        /// <summary>Атомарная запись текста: временный файл + замена. История — в backups\.</summary>
        public static void WriteAtomic(string path, string text)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string temp = path + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));

            if (!File.Exists(path))
            {
                File.Move(temp, path);
                return;
            }

            try
            {
                File.Replace(temp, path, null);
            }
            catch (Exception)
            {
                // File.Replace не работает на некоторых ФС/без прав — откатываемся на копирование.
                File.Copy(temp, path, true);
                TryDelete(temp);
            }
        }

        public static string ReadText(string path)
        {
            return File.ReadAllText(path, Encoding.UTF8);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        private static string ChooseDataDir()
        {
            string[] candidates = new string[]
            {
                _exeDir,
                Path.Combine(SafeFolder(Environment.SpecialFolder.CommonApplicationData), "OPCWebServer"),
                Path.Combine(SafeFolder(Environment.SpecialFolder.LocalApplicationData), "OPCWebServer")
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                string dir = candidates[i];
                if (string.IsNullOrEmpty(dir)) continue;
                if (IsWritable(dir)) return dir;
            }

            // Совсем плохой случай (нет прав нигде) — вернём каталог программы,
            // пусть ошибки записи всплывут в логе явно.
            return _exeDir;
        }

        private static string SafeFolder(Environment.SpecialFolder folder)
        {
            try { return Environment.GetFolderPath(folder); }
            catch (Exception) { return null; }
        }

        private static bool IsWritable(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".write-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Гарантирует наличие dashboard.json: восстанавливает из шаблона
        /// dashboard.template.json и переносит файл из прежнего каталога данных.
        /// </summary>
        private static void EnsureDashboard()
        {
            try
            {
                string template = Path.Combine(_wwwRoot, "dashboard.template.json");

                // 1. Файла нет вообще — восстанавливаем из шаблона.
                if (!File.Exists(_dashboardPath) && File.Exists(template))
                {
                    File.Copy(template, _dashboardPath);
                    Log.Info("dashboard.json восстановлен из шаблона.");
                }

                // 2. Обновление с версии, где дашборд лежал в каталоге данных:
                //    переносим его только если текущий файл отсутствует
                //    или всё ещё совпадает с шаблоном (то есть не редактировался).
                string legacy = Path.Combine(_dataDir, "dashboard.json");
                if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(_dashboardPath), StringComparison.OrdinalIgnoreCase))
                    return;
                if (!File.Exists(legacy)) return;

                bool targetMissing = !File.Exists(_dashboardPath);
                bool targetIsTemplate = File.Exists(_dashboardPath) && File.Exists(template) && FilesEqual(_dashboardPath, template);

                if (targetMissing || targetIsTemplate)
                {
                    File.Copy(legacy, _dashboardPath, true);
                    Log.Info("dashboard.json перенесён из " + _dataDir + " в " + Path.GetDirectoryName(_dashboardPath));

                    // Старая копия больше не нужна — иначе непонятно, какая из двух рабочая.
                    try { File.Delete(legacy); }
                    catch (Exception) { }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Не удалось подготовить dashboard.json: " + ex.Message);
            }
        }

        private static bool FilesEqual(string left, string right)
        {
            try
            {
                FileInfo a = new FileInfo(left);
                FileInfo b = new FileInfo(right);
                if (a.Length != b.Length) return false;

                byte[] first = File.ReadAllBytes(left);
                byte[] second = File.ReadAllBytes(right);
                if (first.Length != second.Length) return false;

                for (int i = 0; i < first.Length; i++)
                {
                    if (first[i] != second[i]) return false;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void MigrateLegacyFile(string fileName, string target)
        {
            try
            {
                if (File.Exists(target)) return;

                string legacy = Path.Combine(_exeDir, fileName);
                if (!File.Exists(legacy)) return;
                if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return;

                File.Copy(legacy, target);
            }
            catch (Exception ex)
            {
                Log.Warn("Не удалось перенести " + fileName + " в каталог данных: " + ex.Message);
            }
        }
    }
}
