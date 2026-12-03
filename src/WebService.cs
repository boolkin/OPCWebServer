using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OPCWebServer
{
    /// <summary>
    /// HTTP-сервер: отдача данных тегов, health-check, статика и приём dashboard.json.
    ///
    /// Что исправлено по сравнению с прежней версией:
    ///  - нет async void: любое исключение запроса больше не убивает процесс;
    ///  - Stop() действительно останавливает приём (Abort + ожидание цикла),
    ///    поэтому рестарт не упирается в "address already in use";
    ///  - запись dashboard.json атомарная и с проверкой JSON, поэтому битый
    ///    запрос не оставляет пустой дашборд;
    ///  - статика проверяется канонизацией пути (защита от выхода из wwwroot),
    ///    отдаётся с правильным Content-Type;
    ///  - /dashboard.json читается из каталога данных, а не из wwwroot,
    ///    поэтому программа работает и из Program Files;
    ///  - добавлен /api/health для контроля "жив ли шлюз и свежие ли данные".
    /// </summary>
    public sealed class WebService : IDisposable
    {
        private const int MaxBodyBytes = 4 * 1024 * 1024;
        private const int MaxConcurrentRequests = 32;

        private static readonly Dictionary<string, string> ContentTypes = BuildContentTypes();

        private readonly object _sync = new object();
        private readonly SemaphoreSlim _slots = new SemaphoreSlim(MaxConcurrentRequests, MaxConcurrentRequests);

        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private Task _loop;
        private string _root;
        private string _allowedOrigin = "*";
        private Func<string> _tagsJson;
        private Func<string> _healthJson;
        private AuthService _auth;
        private volatile bool _listening;
        private long _requests;
        private long _errors;
        private string _lastError = "";

        public bool IsListening { get { return _listening; } }
        public bool AuthRequired { get { AuthService auth = _auth; return auth != null && auth.Enabled; } }
        public long Requests { get { return Interlocked.Read(ref _requests); } }
        public long Errors { get { return Interlocked.Read(ref _errors); } }
        public string LastError { get { return _lastError; } }

        /// <summary>Запускает прослушивание. Возвращает false и текст ошибки при неудаче.</summary>
        public bool Start(WebSettings settings, AuthService auth, Func<string> tagsJson, Func<string> healthJson, out string error)
        {
            error = null;

            if (settings == null || !settings.Enabled)
            {
                error = "Веб-сервер отключён в настройках.";
                return false;
            }

            _auth = auth;
            _tagsJson = tagsJson;
            _healthJson = healthJson;
            _allowedOrigin = string.IsNullOrEmpty(settings.AllowedOrigin) ? "*" : settings.AllowedOrigin;
            _root = Path.Combine(Paths.ExeDir, string.IsNullOrEmpty(settings.StaticFolder) ? "wwwroot" : settings.StaticFolder);
            if (!Directory.Exists(_root)) Log.Warn("Каталог статики не найден: " + _root + " (страница дашборда будет недоступна).");

            string host = string.IsNullOrEmpty(settings.BindHost) ? "*" : settings.BindHost.Trim();
            string prefix = "http://" + host + ":" + settings.Port + "/";

            HttpListener listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.IgnoreWriteExceptions = true;

            try
            {
                listener.Start();
            }
            catch (HttpListenerException ex)
            {
                TryClose(listener);
                error = DescribeListenError(ex, prefix, settings.Port);
                _lastError = error;
                Log.Error(error);
                return false;
            }
            catch (Exception ex)
            {
                TryClose(listener);
                error = "Не удалось запустить веб-сервер на " + prefix + ": " + ex.Message;
                _lastError = error;
                Log.Error(error, ex);
                return false;
            }

            _listener = listener;
            _cts = new CancellationTokenSource();
            _listening = true;
            _loop = Task.Run(new Func<Task>(ListenLoop));

            Log.Info("Веб-сервер слушает " + prefix + " (каталог: " + _root + ")");
            return true;
        }

        public void Stop()
        {
            CancellationTokenSource cts;
            HttpListener listener;
            Task loop;

            lock (_sync)
            {
                cts = _cts;
                listener = _listener;
                loop = _loop;
                _cts = null;
                _listener = null;
                _loop = null;
                _listening = false;
            }

            if (cts != null)
            {
                try { cts.Cancel(); }
                catch (Exception) { }
            }

            if (listener != null)
            {
                try { listener.Abort(); }
                catch (Exception) { }
            }

            bool finished = true;
            if (loop != null)
            {
                try { finished = loop.Wait(3000); }
                catch (Exception) { finished = true; }
            }

            if (listener != null) TryClose(listener);

            // CTS освобождаем только если цикл гарантированно завершился:
            // иначе обращение к токену из живого цикла бросит ObjectDisposedException.
            if (cts != null && finished) cts.Dispose();
        }

        public void Dispose()
        {
            Stop();
            // Семафор намеренно не уничтожаем: обработчики запросов могут ещё
            // выполняться и обращаться к нему. Сам объект соберёт GC.
        }

        private async Task ListenLoop()
        {
            HttpListener listener = _listener;
            CancellationToken token = _cts.Token;

            while (!token.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
                catch (HttpListenerException)
                {
                    if (token.IsCancellationRequested) break;
                    continue;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    Log.Warn("HTTP: ошибка приёма запроса: " + ex.Message);
                    continue;
                }

                HttpListenerContext captured = context;
                ThreadPool.QueueUserWorkItem(delegate { HandleSafely(captured); });
            }
        }

        private void HandleSafely(HttpListenerContext context)
        {
            bool acquired = false;

            try
            {
                try { acquired = _slots.Wait(5000); }
                catch (Exception) { acquired = true; } // семафор уже освобождён при остановке

                if (!acquired)
                {
                    TryWriteStatus(context, 503);
                    return;
                }

                Handle(context);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errors);
                Log.Error("HTTP " + SafeUrl(context) + ": " + ex.Message, ex);
                TryWriteStatus(context, 500);
            }
            finally
            {
                // Ни одно исключение не должно выйти из обработчика пула потоков:
                // в .NET Framework это завершает процесс.
                if (acquired)
                {
                    try { _slots.Release(); }
                    catch (Exception) { }
                }
            }
        }

        private void Handle(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            HttpListenerResponse response = context.Response;

            Interlocked.Increment(ref _requests);

            ApplyCommonHeaders(response);

            string method = request.HttpMethod.ToUpperInvariant();

            if (method == "OPTIONS")
            {
                response.StatusCode = 204;
                response.Close();
                return;
            }

            string path = NormalizePath(request);
            bool headOnly = method == "HEAD";

            Log.Debug("HTTP " + method + " " + path);

            if (path == "/api/tags")
            {
                if (method != "GET" && !headOnly) { MethodNotAllowed(response); return; }
                Func<string> getter = _tagsJson;
                string json = getter == null ? "[]" : (getter() ?? "[]");
                SendText(response, 200, "application/json; charset=utf-8", json, headOnly);
                return;
            }

            if (path == "/api/health")
            {
                if (method != "GET" && !headOnly) { MethodNotAllowed(response); return; }
                Func<string> getter = _healthJson;
                string json = getter == null ? "{}" : (getter() ?? "{}");
                SendText(response, 200, "application/json; charset=utf-8", json, headOnly);
                return;
            }

            if (path == "/api/auth")
            {
                if (method != "POST") { MethodNotAllowed(response); return; }
                HandleAuth(request, response);
                return;
            }

            if (path == "/api/save")
            {
                if (method != "POST") { MethodNotAllowed(response); return; }
                HandleSave(request, response);
                return;
            }

            if (method != "GET" && !headOnly)
            {
                MethodNotAllowed(response);
                return;
            }

            if (path == "/dashboard.json")
            {
                ServeDashboard(response, headOnly);
                return;
            }

            ServeStatic(path, response, headOnly);
        }

        private void HandleSave(HttpListenerRequest request, HttpListenerResponse response)
        {
            if (!IsAuthorized(request))
            {
                SendText(response, 401, "application/json; charset=utf-8",
                    "{\"error\":\"Требуется пароль редактора\"}", false);
                return;
            }

            bool tooLarge;
            string body = ReadBody(request, MaxBodyBytes, out tooLarge);

            if (tooLarge)
            {
                SendText(response, 413, "text/plain; charset=utf-8", "Слишком большой файл дашборда.", false);
                return;
            }

            if (string.IsNullOrEmpty(body))
            {
                SendText(response, 400, "application/json; charset=utf-8", "{\"error\":\"Пустой запрос\"}", false);
                return;
            }

            try
            {
                // Проверяем, что это действительно JSON, прежде чем затирать рабочий дашборд.
                Json.Parse(body);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errors);
                Log.Warn("Отклонён dashboard.json: " + ex.Message);
                SendText(response, 400, "application/json; charset=utf-8",
                    "{\"error\":" + Json.Serialize(ex.Message) + "}", false);
                return;
            }

            string existing = null;
            try
            {
                if (File.Exists(Paths.DashboardPath)) existing = File.ReadAllText(Paths.DashboardPath);
            }
            catch (Exception) { }

            if (existing != null && string.Equals(existing, body, StringComparison.Ordinal))
            {
                Log.Info("dashboard.json не изменился — сохранение пропущено.");
                SendText(response, 200, "application/json; charset=utf-8",
                    "{\"message\":\"Saved\",\"changed\":false}", false);
                return;
            }

            // Старую версию — в бэкапы, новую — на место.
            string backup = Paths.BackupDashboard();
            Paths.WriteAtomic(Paths.DashboardPath, body);

            Log.Info("dashboard.json сохранён: " + Paths.DashboardPath +
                     (backup != null ? " (предыдущая версия: " + backup + ")" : " (первая версия)"));
            SendText(response, 200, "application/json; charset=utf-8", "{\"message\":\"Saved\"}", false);
        }

        private void HandleAuth(HttpListenerRequest request, HttpListenerResponse response)
        {
            string client = ClientKey(request);

            int retryAfter;
            if (_auth != null && _auth.IsBlocked(client, out retryAfter))
            {
                response.AddHeader("Retry-After", retryAfter.ToString());
                SendText(response, 429, "application/json; charset=utf-8",
                    "{\"error\":\"Слишком много попыток. Повторите через " + retryAfter + " с.\"}", false);
                return;
            }

            bool tooLarge;
            string body = ReadBody(request, 4096, out tooLarge);
            if (tooLarge)
            {
                SendText(response, 413, "text/plain; charset=utf-8", "Слишком большой запрос.", false);
                return;
            }

            string password = "";
            try
            {
                Dictionary<string, object> payload = Json.AsObject(Json.Parse(body));
                password = Json.GetString(payload, "password", "");
            }
            catch (Exception)
            {
                SendText(response, 400, "application/json; charset=utf-8", "{\"error\":\"Неверный запрос\"}", false);
                return;
            }

            // Защита отключена — отдаём пустой токен, редактор работает без него.
            if (_auth == null || !_auth.Enabled)
            {
                SendText(response, 200, "application/json; charset=utf-8", "{\"token\":\"\"}", false);
                return;
            }

            if (!_auth.CheckPassword(password))
            {
                _auth.RegisterFailure(client);
                Thread.Sleep(300); // замедляем перебор
                SendText(response, 401, "application/json; charset=utf-8",
                    "{\"error\":\"Неверный пароль\"}", false);
                return;
            }

            _auth.RegisterSuccess(client);
            string token = _auth.IssueToken();
            Log.Info("Редактор: успешный вход с " + client);
            SendText(response, 200, "application/json; charset=utf-8",
                "{\"token\":" + Json.Serialize(token) + "}", false);
        }

        private bool IsAuthorized(HttpListenerRequest request)
        {
            if (_auth == null || !_auth.Enabled) return true;
            return _auth.ValidateToken(request.Headers["X-Auth-Token"]);
        }

        private static string ClientKey(HttpListenerRequest request)
        {
            try
            {
                return request.RemoteEndPoint == null ? "?" : request.RemoteEndPoint.Address.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private void ServeDashboard(HttpListenerResponse response, bool headOnly)
        {
            string path = Paths.DashboardPath;

            if (!File.Exists(path))
            {
                SendText(response, 404, "text/plain; charset=utf-8", "dashboard.json не найден", headOnly);
                return;
            }

            SendFile(response, path, "application/json; charset=utf-8", headOnly);
        }

        private void ServeStatic(string path, HttpListenerResponse response, bool headOnly)
        {
            string relative = path == "/" ? "/index.html" : path;

            string fullPath;
            if (!TryResolveStaticPath(relative, out fullPath))
            {
                SendText(response, 403, "text/plain; charset=utf-8", "Запрещено", headOnly);
                return;
            }

            if (!File.Exists(fullPath))
            {
                SendText(response, 404, "text/plain; charset=utf-8", "Файл не найден: " + relative, headOnly);
                return;
            }

            SendFile(response, fullPath, ContentTypeFor(fullPath), headOnly);
        }

        private bool TryResolveStaticPath(string relative, out string fullPath)
        {
            fullPath = null;

            if (string.IsNullOrEmpty(_root) || string.IsNullOrEmpty(relative)) return false;
            if (relative.IndexOf('\0') >= 0) return false;
            if (relative.IndexOf("..", StringComparison.Ordinal) >= 0) return false;

            string trimmed = relative.TrimStart('/').Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

            try
            {
                string root = Path.GetFullPath(_root);
                string candidate = Path.GetFullPath(Path.Combine(root, trimmed));

                if (!candidate.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                                          StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                fullPath = candidate;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void SendFile(HttpListenerResponse response, string path, string contentType, bool headOnly)
        {
            byte[] buffer;
            try
            {
                buffer = File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                SendText(response, 500, "text/plain; charset=utf-8", "Ошибка чтения файла: " + ex.Message, headOnly);
                return;
            }

            response.ContentType = contentType;
            response.ContentLength64 = buffer.Length;
            response.Headers["Cache-Control"] = "no-cache";
            response.StatusCode = 200;

            if (!headOnly)
            {
                response.OutputStream.Write(buffer, 0, buffer.Length);
            }
            response.Close();
        }

        private static void SendText(HttpListenerResponse response, int status, string contentType, string text, bool headOnly)
        {
            byte[] buffer = Encoding.UTF8.GetBytes(text ?? "");

            try
            {
                response.StatusCode = status;
                response.ContentType = contentType;
                response.ContentLength64 = buffer.Length;
                response.Headers["Cache-Control"] = "no-store";

                if (!headOnly)
                {
                    response.OutputStream.Write(buffer, 0, buffer.Length);
                }
            }
            finally
            {
                try { response.Close(); }
                catch (Exception) { }
            }
        }

        private void ApplyCommonHeaders(HttpListenerResponse response)
        {
            try
            {
                string origin = _allowedOrigin;
                response.AddHeader("Access-Control-Allow-Origin", origin);
                if (origin != "*") response.AddHeader("Vary", "Origin");

                response.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
                response.AddHeader("Access-Control-Allow-Headers", "Content-Type, X-Auth-Token");
                response.AddHeader("X-Content-Type-Options", "nosniff");
            }
            catch (Exception)
            {
                // заголовки уже могли быть отправлены
            }
        }

        private static void MethodNotAllowed(HttpListenerResponse response)
        {
            SendText(response, 405, "text/plain; charset=utf-8", "Метод не поддерживается", false);
        }

        private static void TryWriteStatus(HttpListenerContext context, int status)
        {
            try
            {
                context.Response.StatusCode = status;
                context.Response.ContentLength64 = 0;
                context.Response.Close();
            }
            catch (Exception) { }
        }

        private static string NormalizePath(HttpListenerRequest request)
        {
            string raw = request.Url == null ? "/" : request.Url.AbsolutePath;

            try
            {
                raw = Uri.UnescapeDataString(raw);
            }
            catch (Exception)
            {
                return "/";
            }

            if (!raw.StartsWith("/", StringComparison.Ordinal)) raw = "/" + raw;
            if (raw.Length > 1 && raw.EndsWith("/", StringComparison.Ordinal)) raw = raw.TrimEnd('/');
            if (raw.Length == 0) raw = "/";

            return raw.ToLowerInvariant();
        }

        private static string ReadBody(HttpListenerRequest request, int maxBytes, out bool tooLarge)
        {
            tooLarge = false;

            if (request.ContentLength64 > maxBytes)
            {
                tooLarge = true;
                return null;
            }

            using (MemoryStream buffer = new MemoryStream())
            {
                byte[] chunk = new byte[16 * 1024];
                int read;

                while ((read = request.InputStream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > maxBytes)
                    {
                        tooLarge = true;
                        return null;
                    }
                }

                return Encoding.UTF8.GetString(buffer.ToArray());
            }
        }

        private static string SafeUrl(HttpListenerContext context)
        {
            try { return context.Request.Url == null ? "?" : context.Request.Url.PathAndQuery; }
            catch (Exception) { return "?"; }
        }

        private static string ContentTypeFor(string path)
        {
            string extension = Path.GetExtension(path);
            if (string.IsNullOrEmpty(extension)) return "application/octet-stream";

            string contentType;
            if (ContentTypes.TryGetValue(extension.ToLowerInvariant(), out contentType)) return contentType;
            return "application/octet-stream";
        }

        private static Dictionary<string, string> BuildContentTypes()
        {
            Dictionary<string, string> types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            types[".html"] = "text/html; charset=utf-8";
            types[".htm"] = "text/html; charset=utf-8";
            types[".css"] = "text/css; charset=utf-8";
            types[".js"] = "application/javascript; charset=utf-8";
            types[".json"] = "application/json; charset=utf-8";
            types[".svg"] = "image/svg+xml";
            types[".ico"] = "image/x-icon";
            types[".png"] = "image/png";
            types[".jpg"] = "image/jpeg";
            types[".jpeg"] = "image/jpeg";
            types[".gif"] = "image/gif";
            types[".woff"] = "font/woff";
            types[".woff2"] = "font/woff2";
            types[".ttf"] = "font/ttf";
            types[".map"] = "application/json; charset=utf-8";
            types[".txt"] = "text/plain; charset=utf-8";
            types[".xml"] = "application/xml; charset=utf-8";
            return types;
        }

        private static void TryClose(HttpListener listener)
        {
            try { listener.Close(); }
            catch (Exception) { }
        }

        private static string DescribeListenError(HttpListenerException ex, string prefix, int port)
        {
            string hint =
                "Скорее всего, нет прав на прослушивание " + prefix + "." + Environment.NewLine +
                "Один раз выполните от имени администратора:" + Environment.NewLine +
                "  netsh http add urlacl url=http://*:" + port + "/ user=%USERNAME%" + Environment.NewLine +
                "Либо укажите в config.json \"BindHost\": \"localhost\", чтобы слушать только этот компьютер.";

            switch (ex.ErrorCode)
            {
                case 5: // access denied
                    return "Доступ запрещён (" + ex.Message + ")." + Environment.NewLine + hint;

                case 183: // already exists
                case 32:  // sharing violation
                    return "Порт " + port + " уже используется другим приложением. Закройте его или смените Port в config.json.";

                default:
                    return "Не удалось запустить веб-сервер: " + ex.Message + Environment.NewLine + hint;
            }
        }
    }
}
