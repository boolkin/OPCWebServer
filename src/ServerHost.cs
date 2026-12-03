using System;
using System.Collections.Generic;
using System.Globalization;

namespace OPCWebServer
{
    /// <summary>
    /// Управляет жизненным циклом OPC + Web + UDP.
    ///
    /// Раньше роль "состояния" играл bool isRunning, из-за чего кнопка
    /// "Сохранить" останавливала сервер, а ошибка на середине запуска
    /// оставляла половину ресурсов висеть. Теперь есть явные состояния
    /// и отдельные операции Start/Stop/Restart.
    /// </summary>
    public sealed class ServerHost : IDisposable
    {
        private readonly object _gate = new object();

        private OpcWorker _worker;
        private WebService _web;
        private UdpService _udp;
        private AppConfig _config;
        private ServerState _state = ServerState.Stopped;
        private string _lastError = "";
        private bool _disposed;

        /// <summary>Вызывается при смене состояния и при каждом обновлении данных.</summary>
        public event Action StateChanged;

        public ServerState State
        {
            get { lock (_gate) { return _state; } }
        }

        public string LastError
        {
            get { lock (_gate) { return _lastError; } }
        }

        public ServerState StateSafe { get { return State; } }

        public bool WebListening
        {
            get { WebService web = _web; return web != null && web.IsListening; }
        }

        public bool OpcConnected
        {
            get { OpcWorker worker = _worker; return worker != null && worker.OpcConnected; }
        }

        public int TagCount
        {
            get { OpcWorker worker = _worker; return worker == null ? 0 : worker.TagCount; }
        }

        public long Updates
        {
            get { OpcWorker worker = _worker; return worker == null ? 0 : worker.Updates; }
        }

        public DateTime LastUpdateUtc
        {
            get { OpcWorker worker = _worker; return worker == null ? DateTime.MinValue : worker.LastUpdateUtc; }
        }

        public void Start(AppConfig config)
        {
            StartCore(config, false);
        }

        /// <summary>Запуск только веб-части: страница дашборда работает без OPC.</summary>
        public void StartWebOnly(AppConfig config)
        {
            StartCore(config, true);
        }

        public void Restart(AppConfig config)
        {
            Stop();
            Start(config);
        }

        /// <summary>
        /// Применяет новый список тегов к работающему опросу: воркер пересоздаёт
        /// подписку OPC, веб-сервер и UDP при этом не останавливаются.
        /// </summary>
        public void UpdateTags(List<TagConfig> tags)
        {
            OpcWorker worker;
            AppConfig config;

            lock (_gate)
            {
                worker = _worker;
                config = _config;
            }

            if (worker == null || config == null || tags == null) return;

            worker.UpdateTags(config.OpcSettings.RefreshRateMs, CloneTags(tags));
            Log.Info("Список тегов применён: " + tags.Count);
        }

        public void Stop()
        {
            OpcWorker worker;
            WebService web;
            UdpService udp;

            lock (_gate)
            {
                if (_state == ServerState.Stopped && _worker == null && _web == null && _udp == null) return;

                _state = ServerState.Stopping;
                worker = _worker;
                web = _web;
                udp = _udp;
                _worker = null;
                _web = null;
                _udp = null;
            }

            RaiseStateChanged();

            // Источник данных останавливаем первым, приёмник UDP — вторым,
            // HTTP — последним, чтобы страница не получала ошибки раньше времени.
            if (worker != null)
            {
                worker.Changed -= OnWorkerChanged;
                worker.Dispose();
            }
            if (udp != null) udp.Dispose();
            if (web != null) web.Dispose();

            lock (_gate) { _state = ServerState.Stopped; }
            RaiseStateChanged();
            Log.Info("Сервер остановлен.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }

        private void StartCore(AppConfig config, bool webOnly)
        {
            if (config == null) throw new ArgumentNullException("config");

            lock (_gate)
            {
                if (_disposed) return;
                if (_state == ServerState.Starting || _state == ServerState.Running || _state == ServerState.Stopping) return;
                _state = ServerState.Starting;
                _lastError = "";
                _config = config;
            }
            RaiseStateChanged();

            try
            {
                if (config.WebSettings.Enabled)
                {
                    WebService web = new WebService();
                    string error;
                    AuthService auth = new AuthService(config.WebSettings.EditorPasswordHash, config.WebSettings.AuthTokenMinutes);
                    if (!web.Start(config.WebSettings, auth, GetTagsJson, GetHealthJson, out error))
                    {
                        web.Dispose();
                        throw new InvalidOperationException(error);
                    }
                    _web = web;
                }
                else
                {
                    Log.Warn("WebSettings.Enabled = false: HTTP-сервер не запущен.");
                }

                string udpError;
                UdpService udp = UdpService.Create(config.UdpSettings, out udpError);
                if (udpError != null) Log.Warn(udpError);
                _udp = udp;

                if (!webOnly)
                {
                    OpcWorker worker = new OpcWorker();
                    worker.Changed += OnWorkerChanged;
                    _worker = worker;

                    if (string.IsNullOrEmpty((config.OpcSettings.ServerId ?? "").Trim()))
                    {
                        Log.Warn("OpcSettings.ServerId не задан: сбор данных не начнётся, пока не указан сервер.");
                    }

                    // Копия тегов: во время работы пользователь может править таблицу.
                    worker.Start(config.OpcSettings.ServerId,
                                 config.OpcSettings.RefreshRateMs,
                                 CloneTags(config.Tags),
                                 udp);
                }

                lock (_gate)
                {
                    _state = ServerState.Running;
                    _lastError = "";
                }

                Log.Info("Запуск выполнен. OPC: " +
                         (webOnly ? "отключён (режим «только Web»)" : "'" + config.OpcSettings.ServerId + "'") +
                         ", тегов: " + config.Tags.Count +
                         ", web: " + (config.WebSettings.Enabled ? ":" + config.WebSettings.Port.ToString(CultureInfo.InvariantCulture) : "выкл") +
                         ", udp: " + (udp == null ? "выкл" : config.UdpSettings.RemoteIp + ":" + config.UdpSettings.RemotePort.ToString(CultureInfo.InvariantCulture)));
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Log.Error("Не удалось запустить сервер: " + ex.Message, ex);

                CleanupPartial();

                lock (_gate) { _state = ServerState.Faulted; }
            }

            RaiseStateChanged();
        }

        private void CleanupPartial()
        {
            OpcWorker worker = _worker;
            WebService web = _web;
            UdpService udp = _udp;
            _worker = null;
            _web = null;
            _udp = null;

            if (worker != null)
            {
                worker.Changed -= OnWorkerChanged;
                try { worker.Dispose(); }
                catch (Exception) { }
            }
            if (udp != null)
            {
                try { udp.Dispose(); }
                catch (Exception) { }
            }
            if (web != null)
            {
                try { web.Dispose(); }
                catch (Exception) { }
            }
        }

        private static List<TagConfig> CloneTags(List<TagConfig> source)
        {
            List<TagConfig> copy = new List<TagConfig>();
            if (source == null) return copy;

            for (int i = 0; i < source.Count; i++)
            {
                TagConfig original = source[i];
                if (original == null) continue;

                TagConfig tag = new TagConfig();
                tag.Id = original.Id;
                tag.Address = original.Address;
                tag.DataType = original.DataType;
                tag.Multiplier = original.Multiplier;
                tag.Offset = original.Offset;
                tag.Invert = original.Invert;
                tag.UdpSend = original.UdpSend;
                copy.Add(tag);
            }
            return copy;
        }

        private string GetTagsJson()
        {
            OpcWorker worker = _worker;
            return worker == null ? "[]" : worker.TagsJson;
        }

        private void OnWorkerChanged()
        {
            RaiseStateChanged();
        }

        private void RaiseStateChanged()
        {
            Action handler = StateChanged;
            if (handler == null) return;

            try { handler(); }
            catch (Exception ex) { Log.Error("Ошибка обработчика StateChanged", ex); }
        }

        /// <summary>Состояние в формате JSON для GET /api/health.</summary>
        public string GetHealthJson()
        {
            OpcWorker worker = _worker;
            WebService web = _web;
            ServerState state = State;
            string error = LastError;

            DateTime lastUpdate = worker == null ? DateTime.MinValue : worker.LastUpdateUtc;
            double ageMs = -1;
            if (lastUpdate != DateTime.MinValue) ageMs = (DateTime.UtcNow - lastUpdate).TotalMilliseconds;

            string appName = _config != null && _config.OpcSettings != null && !string.IsNullOrEmpty(_config.OpcSettings.AppName)
                ? _config.OpcSettings.AppName
                : "OPC Web";

            JsonObject root = new JsonObject();
            root.Add("appName", appName);
            root.Add("timeUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            root.Add("state", state.ToString());
            root.Add("opc", worker == null ? "off" : (worker.OpcConnected ? "connected" : "disconnected"));
            root.Add("web", web != null && web.IsListening ? "listening" : "off");
            root.Add("auth", web != null && web.AuthRequired ? "on" : "off");
            root.Add("tags", TagCount);
            root.Add("updates", Updates);
            root.Add("ageMs", ageMs < 0 ? (object)null : (object)(long)ageMs);
            root.Add("lastUpdateUtc", lastUpdate == DateTime.MinValue
                ? null
                : (object)lastUpdate.ToString("o", CultureInfo.InvariantCulture));
            root.Add("requests", web == null ? 0 : web.Requests);
            root.Add("httpErrors", web == null ? 0 : web.Errors);

            string workerError = worker == null ? "" : worker.LastError;
            string combined = error;
            if (!string.IsNullOrEmpty(workerError))
                combined = string.IsNullOrEmpty(combined) ? workerError : combined + " | " + workerError;
            root.Add("lastError", string.IsNullOrEmpty(combined) ? null : (object)combined);

            return Json.Serialize(root);
        }
    }
}
