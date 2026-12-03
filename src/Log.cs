using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace OPCWebServer
{
    /// <summary>
    /// Простое потокобезопасное логирование в файл с ротацией и кольцевым
    /// буфером для окна диагностики. Заменяет прежние пустые catch-блоки:
    /// любая проглоченная ошибка теперь видна в логе.
    /// </summary>
    public static class Log
    {
        private const int RecentLimit = 500;
        private const long MaxFileBytes = 1024 * 1024; // 1 МБ на файл
        private const int MaxFiles = 3;                // текущий + 2 архива = 3 МБ

        private static readonly object Sync = new object();
        private static readonly Queue<string> Recent = new Queue<string>(RecentLimit);
        private static string _path;
        private static long _size;
        private static bool _verbose;
        private static bool _fileFailed;

        /// <summary>Событие вызывается из того потока, который пишет лог.</summary>
        public static event Action<string> LineWritten;

        public static bool Verbose
        {
            get { return _verbose; }
            set { _verbose = value; }
        }

        public static void Init(string path)
        {
            lock (Sync)
            {
                _path = path;
                _size = 0;
                _fileFailed = false;
                try
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    if (File.Exists(path)) _size = new FileInfo(path).Length;
                }
                catch (Exception)
                {
                    _fileFailed = true;
                }
            }
        }

        public static void Info(string message) { Write("INFO ", message, null); }
        public static void Warn(string message) { Write("WARN ", message, null); }
        public static void Error(string message) { Write("ERROR", message, null); }
        public static void Error(string message, Exception exception) { Write("ERROR", message, exception); }
        public static void Debug(string message) { if (_verbose) Write("DEBUG", message, null); }

        public static string[] GetRecent()
        {
            lock (Sync)
            {
                return Recent.ToArray();
            }
        }

        private static void Write(string level, string message, Exception exception)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) +
                          " [" + level + "] " + (message == null ? "" : message);
            if (exception != null) line += Environment.NewLine + exception;

            lock (Sync)
            {
                Recent.Enqueue(line);
                while (Recent.Count > RecentLimit) Recent.Dequeue();
                AppendToFile(line);
            }

            Action<string> handler = LineWritten;
            if (handler != null)
            {
                try { handler(line); }
                catch (Exception) { /* логгер не должен падать из-за подписчика */ }
            }
        }

        private static void AppendToFile(string line)
        {
            if (_path == null || _fileFailed) return;

            try
            {
                string text = line + Environment.NewLine;
                int bytes = Encoding.UTF8.GetByteCount(text);

                if (_size + bytes > MaxFileBytes) Rotate();
                File.AppendAllText(_path, text, new UTF8Encoding(false));
                _size += bytes;
            }
            catch (Exception)
            {
                // Диск может быть недоступен/только для чтения. Не роняем программу,
                // просто перестаём писать в файл (в кольцевом буфере всё останется).
                _fileFailed = true;
            }
        }

        /// <summary>Удаляет файл лога и архивы, очищает буфер окна диагностики.</summary>
        public static void Clear()
        {
            lock (Sync)
            {
                Recent.Clear();

                try
                {
                    for (int i = 0; i < MaxFiles; i++)
                    {
                        string path = i == 0 ? _path : _path + "." + i.ToString(CultureInfo.InvariantCulture);
                        if (path != null && File.Exists(path)) File.Delete(path);
                    }
                    _size = 0;
                    _fileFailed = false;
                }
                catch (Exception)
                {
                    // Не смогли удалить (файл занят) — просто продолжаем писать.
                }
            }
        }

        private static void Rotate()
        {
            try
            {
                for (int i = MaxFiles - 2; i >= 1; i--)
                {
                    string from = _path + "." + i.ToString(CultureInfo.InvariantCulture);
                    string to = _path + "." + (i + 1).ToString(CultureInfo.InvariantCulture);
                    if (File.Exists(from))
                    {
                        if (File.Exists(to)) File.Delete(to);
                        File.Move(from, to);
                    }
                }
                if (File.Exists(_path)) File.Delete(_path);
                _size = 0;
            }
            catch (Exception)
            {
                // Не смогли ротировать — просто продолжим писать в тот же файл.
            }
        }
    }
}
