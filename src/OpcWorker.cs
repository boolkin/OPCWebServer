using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace OPCWebServer
{
    /// <summary>
    /// Единственный поток, который работает с OPC (COM).
    ///
    /// Раньше чтение шло из таймера на пуле потоков без инициализации COM и без
    /// защиты от наложения тиков: при медленном сервере два потока одновременно
    /// дергали одну и ту же группу. Здесь:
    ///   - все COM-вызовы в одном MTA-потоке, тики не накладываются;
    ///   - данные приходят событием DataChanged (сервер сам присылает изменения);
    ///   - раз в 5 секунд контрольное чтение: проверка живости и добор значений;
    ///   - при любой ошибке — отключение и переподключение с нарастающей паузой;
    ///   - публикация (JSON + UDP) строго раз в interval, независимо от джиттера OPC.
    /// </summary>
    public sealed class OpcWorker : IDisposable
    {
        private const int CommandWaitMs = 25;
        private const int ConnectTimeoutBackoffMaxMs = 30000;

        private static readonly TimeSpan ProbePeriod = TimeSpan.FromSeconds(5);

        private readonly object _dataLock = new object();
        private readonly object _stateLock = new object();
        private readonly BlockingCollection<Action> _commands = new BlockingCollection<Action>();
        private readonly Dictionary<string, TagValue> _values = new Dictionary<string, TagValue>(StringComparer.Ordinal);

        private Thread _thread;
        private volatile bool _shutdown;
        private volatile bool _disposed;
        private volatile bool _running;
        private volatile bool _connected;
        private volatile string _json = "[]";
        private volatile string _lastError = "";
        private volatile byte[] _udpBytes = new byte[0];

        private long _updates;
        private long _lastUpdateTicks;

        private string _serverId = "";
        private int _intervalMs = 2000;
        private List<TagConfig> _tags = new List<TagConfig>();
        private List<string> _addresses = new List<string>();
        private UdpService _udp;

        private OpcService _opc;
        private Opc.Da.Subscription _group;

        private DateTime _nextPublishUtc = DateTime.MinValue;
        private DateTime _nextProbeUtc = DateTime.MinValue;
        private DateTime _nextConnectUtc = DateTime.MinValue;
        private int _backoffMs = 1000;
        private DateTime _lastUdpErrorUtc = DateTime.MinValue;

        /// <summary>Вызывается из потока OPC после каждой публикации.</summary>
        public event Action Changed;

        public bool OpcConnected { get { return _connected; } }
        public string TagsJson { get { return _json; } }
        public string LastError { get { return _lastError; } }
        public int TagCount { get { return _addresses.Count; } }

        public long Updates
        {
            get { return Interlocked.Read(ref _updates); }
        }

        public DateTime LastUpdateUtc
        {
            get
            {
                long ticks = Interlocked.Read(ref _lastUpdateTicks);
                if (ticks == 0) return DateTime.MinValue;
                return new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        public void Start(string serverId, int intervalMs, List<TagConfig> tags, UdpService udp)
        {
            lock (_stateLock)
            {
                _serverId = serverId ?? "";
                _intervalMs = intervalMs < 100 ? 100 : intervalMs;
                _tags = tags ?? new List<TagConfig>();
                RebuildAddresses();
                _udp = udp;
            }

            EnsureThread();

            Post(delegate
            {
                _running = true;
                _backoffMs = 1000;
                _nextConnectUtc = DateTime.MinValue;
                _nextPublishUtc = DateTime.UtcNow;
            });
        }

        /// <summary>Применить новый список тегов: подписка будет пересоздана.</summary>
        public void UpdateTags(int intervalMs, List<TagConfig> tags)
        {
            lock (_stateLock)
            {
                _intervalMs = intervalMs < 100 ? 100 : intervalMs;
                _tags = tags ?? new List<TagConfig>();
                RebuildAddresses();
            }

            Post(delegate
            {
                SafeDisconnect();
                _nextConnectUtc = DateTime.UtcNow;
            });
        }

        public void RequestStop()
        {
            Post(delegate
            {
                _running = false;
                SafeDisconnect();
                _json = "[]";
                _udpBytes = new byte[0];
                Interlocked.Exchange(ref _lastUpdateTicks, 0);
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _shutdown = true;
            _running = false;

            try { _commands.CompleteAdding(); }
            catch (Exception) { }

            Thread thread = _thread;
            if (thread != null && thread.IsAlive)
            {
                if (!thread.Join(10000))
                {
                    Log.Warn("Поток OPC не завершился за 10 с — вероятно, завис вызов COM. " +
                             "Программа продолжит работу, поток останется фоновым.");
                }
            }

            _udp = null;
        }

        private void RebuildAddresses()
        {
            List<string> list = new List<string>();
            for (int i = 0; i < _tags.Count; i++)
            {
                if (_tags[i] != null && !string.IsNullOrEmpty(_tags[i].Address)) list.Add(_tags[i].Address);
            }
            _addresses = list;
        }

        private void EnsureThread()
        {
            if (_thread != null && _thread.IsAlive) return;

            _thread = new Thread(ThreadMain);
            _thread.IsBackground = true;
            _thread.Name = "OPC-Worker";
            _thread.Start();
        }

        private void Post(Action action)
        {
            if (_shutdown) return;
            try { _commands.Add(action); }
            catch (Exception) { /* очередь закрыта — поток уже останавливается */ }
        }

        private void ThreadMain()
        {
            bool comInitialized = false;
            try
            {
                comInitialized = Com.Initialize();
            }
            catch (Exception ex)
            {
                SetError("COM: " + ex.Message);
                Log.Error("Не удалось инициализировать COM в потоке OPC", ex);
                return;
            }

            try
            {
                while (!_shutdown)
                {
                    Action command;
                    bool hasCommand;
                    try
                    {
                        hasCommand = _commands.TryTake(out command, CommandWaitMs);
                    }
                    catch (InvalidOperationException)
                    {
                        break; // CompleteAdding
                    }

                    if (hasCommand)
                    {
                        try
                        {
                            if (command != null) command();
                        }
                        catch (Exception ex)
                        {
                            SetError(ex.Message);
                            Log.Error("Ошибка выполнения команды OPC", ex);
                        }
                        continue;
                    }

                    Step();
                }
            }
            catch (Exception ex)
            {
                Log.Error("Поток OPC аварийно остановлен", ex);
            }
            finally
            {
                try { SafeDisconnect(); }
                catch (Exception) { }
                if (comInitialized) Com.Uninitialize();
            }
        }

        private void Step()
        {
            if (!_running) return;

            try
            {
                DateTime now = DateTime.UtcNow;

                if (!_connected)
                {
                    if (now < _nextConnectUtc) return;
                    ConnectInternal(now);
                    return;
                }

                if (now >= _nextProbeUtc)
                {
                    // Пустая подписка (все теги удалены) — читать нечего.
                    if (_group != null && _group.Items != null && _group.Items.Length > 0) Probe(now);
                    else _nextProbeUtc = now.Add(ProbePeriod);
                }
                if (now >= _nextPublishUtc) Publish(now);
            }
            catch (Exception ex)
            {
                SetError(ex.Message);
                Log.Error("Ошибка цикла опроса OPC", ex);
                SafeDisconnect();
                _nextConnectUtc = DateTime.UtcNow.AddSeconds(1);
            }
        }

        private void ConnectInternal(DateTime now)
        {
            OpcService opc = new OpcService();
            List<string> rejected = new List<string>();

            try
            {
                opc.Connect(_serverId);

                string[] addresses;
                List<TagConfig> tags;
                int intervalMs;
                lock (_stateLock)
                {
                    addresses = _addresses.ToArray();
                    tags = _tags;
                    intervalMs = _intervalMs;
                }

                Opc.Da.Subscription subscription = opc.CreateSubscription(addresses, intervalMs, rejected);
                subscription.DataChanged += OnDataChanged;

                Dictionary<string, TagValue> fresh = new Dictionary<string, TagValue>(StringComparer.Ordinal);
                for (int i = 0; i < tags.Count; i++)
                {
                    TagConfig tag = tags[i];
                    if (tag == null || string.IsNullOrEmpty(tag.Address)) continue;
                    TagValue value = new TagValue();
                    value.Address = tag.Address;
                    value.Quality = TagQuality.Unknown;
                    fresh[tag.Address] = value;
                }

                lock (_dataLock)
                {
                    _values.Clear();
                    foreach (KeyValuePair<string, TagValue> pair in fresh) _values[pair.Key] = pair.Value;
                }

                _opc = opc;
                _group = subscription;
                _connected = true;
                _backoffMs = 1000;
                _lastError = "";
                _nextProbeUtc = now.Add(ProbePeriod);
                _nextPublishUtc = now;

                Log.Info("OPC подключён: " + _serverId + ", подписано тегов: " + addresses.Length);

                for (int i = 0; i < rejected.Count; i++)
                {
                    Log.Warn("OPC сервер не принял тег: " + rejected[i]);
                }
            }
            catch (Exception ex)
            {
                try { opc.Dispose(); }
                catch (Exception) { }

                _opc = null;
                _group = null;
                _connected = false;
                SetError(ex.Message);

                _nextConnectUtc = DateTime.UtcNow.AddMilliseconds(_backoffMs);
                Log.Warn("OPC недоступен: " + ex.Message + ". Повтор через " +
                         (_backoffMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " с.");
                _backoffMs = Math.Min(_backoffMs * 2, ConnectTimeoutBackoffMaxMs);
            }
        }

        /// <summary>
        /// Событие подписки OPC DA: (subscriptionHandle, requestHandle, values).
        /// Приходит из COM-потока; данные копируем под локом.
        /// </summary>
        private void OnDataChanged(object subscriptionHandle, object requestHandle, Opc.Da.ItemValueResult[] values)
        {
            if (values == null) return;
            ApplyValues(values, DateTime.UtcNow);
        }

        private void Probe(DateTime now)
        {
            _nextProbeUtc = now.Add(ProbePeriod);

            try
            {
                Opc.Da.ItemValueResult[] values = _opc.ReadGroup();
                if (values == null) throw new InvalidOperationException("OPC вернул пустой ответ на чтение.");
                ApplyValues(values, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                SetError("Чтение OPC: " + ex.Message);
                Log.Warn("Чтение OPC не удалось: " + ex.Message + ". Переподключение.");
                SafeDisconnect();
                _nextConnectUtc = DateTime.UtcNow;
            }
        }

        private void ApplyValues(Opc.Da.ItemValueResult[] values, DateTime receivedUtc)
        {
            List<string> addresses;
            lock (_stateLock) { addresses = _addresses; }

            lock (_dataLock)
            {
                for (int i = 0; i < values.Length; i++)
                {
                    Opc.Da.ItemValueResult item = values[i];
                    if (item == null) continue;

                    string address = item.ItemName;
                    if (string.IsNullOrEmpty(address))
                    {
                        // Часть серверов не заполняет ItemName в ответе — берём по порядку подписки.
                        if (i >= addresses.Count) continue;
                        address = addresses[i];
                    }

                    TagValue value;
                    if (!_values.TryGetValue(address, out value)) continue;

                    value.Value = item.Value;
                    value.Quality = (item.ResultID == Opc.ResultID.S_OK) ? TagQuality.Good : TagQuality.Bad;
                    value.ReceivedUtc = receivedUtc;
                }
            }
        }

        private void Publish(DateTime now)
        {
            _nextPublishUtc = NextDue(_nextPublishUtc, _intervalMs, now);

            List<TagConfig> tags;
            lock (_stateLock)
            {
                tags = _tags;
            }

            int count = tags.Count;
            object[] rawValues = new object[count];
            bool[] good = new bool[count];

            lock (_dataLock)
            {
                for (int i = 0; i < count; i++)
                {
                    TagConfig tag = tags[i];
                    if (tag == null) continue;

                    TagValue value;
                    if (_values.TryGetValue(tag.Address, out value) && value.Value != null)
                    {
                        rawValues[i] = value.Value;
                        good[i] = value.Quality == TagQuality.Good;
                    }
                    else
                    {
                        rawValues[i] = null;
                        good[i] = false;
                    }
                }
            }

            List<object> json = new List<object>(count);
            List<float> floats = new List<float>();

            for (int i = 0; i < count; i++)
            {
                TagConfig tag = tags[i];
                if (tag == null) continue;

                object processed = ConvertValue(rawValues[i], tag);

                JsonObject item = new JsonObject();
                item.Add("id", tag.Id);
                item.Add("addr", tag.Address);
                item.Add("v", processed);
                item.Add("q", good[i] ? 1 : 0);
                json.Add(item);

                if (tag.UdpSend)
                {
                    if (processed is float) floats.Add((float)processed);
                    else if (processed is bool) floats.Add(((bool)processed) ? 1f : 0f);
                }
            }

            byte[] udpBytes = PackFloats(floats);

            _json = OPCWebServer.Json.Serialize(json);
            _udpBytes = udpBytes;
            Interlocked.Increment(ref _updates);
            Interlocked.Exchange(ref _lastUpdateTicks, DateTime.UtcNow.Ticks);

            SendUdp(udpBytes);
            RaiseChanged();
        }

        private static DateTime NextDue(DateTime scheduled, int intervalMs, DateTime now)
        {
            DateTime next = scheduled.AddMilliseconds(intervalMs);
            if (next <= now) next = now.AddMilliseconds(intervalMs);
            return next;
        }

        private void SendUdp(byte[] data)
        {
            UdpService udp = _udp;
            if (udp == null || data == null || data.Length == 0) return;

            try
            {
                udp.Send(data);
            }
            catch (Exception ex)
            {
                if ((DateTime.UtcNow - _lastUdpErrorUtc).TotalSeconds > 60)
                {
                    _lastUdpErrorUtc = DateTime.UtcNow;
                    Log.Warn("UDP: " + ex.Message);
                }
            }
        }

        private static byte[] PackFloats(List<float> values)
        {
            if (values == null || values.Count == 0) return new byte[0];

            byte[] buffer = new byte[values.Count * 4];
            for (int i = 0; i < values.Count; i++)
            {
                float f = values[i];
                if (float.IsNaN(f) || float.IsInfinity(f)) f = 0f; // приёмник не поймёт NaN

                byte[] bytes = BitConverter.GetBytes(f);
                buffer[i * 4] = bytes[0];
                buffer[i * 4 + 1] = bytes[1];
                buffer[i * 4 + 2] = bytes[2];
                buffer[i * 4 + 3] = bytes[3];
            }
            return buffer;
        }

        /// <summary>Та же логика, что и раньше: text/bool/масштабирование, но без падений на кривых данных.</summary>
        private static object ConvertValue(object raw, TagConfig tag)
        {
            if (raw == null) return null;

            if (tag.DataType == "text")
            {
                string text = raw as string;
                if (text != null) return text;
                return Convert.ToString(raw, CultureInfo.InvariantCulture);
            }

            double value;
            if (!TryToDouble(raw, out value)) return null;

            if (tag.DataType == "bool")
            {
                bool flag = value > 0;
                if (tag.Invert) flag = !flag;
                return flag;
            }

            double scaled = value * tag.Multiplier + tag.Offset;
            if (double.IsNaN(scaled) || double.IsInfinity(scaled)) return null;
            return (float)scaled;
        }

        private static bool TryToDouble(object raw, out double value)
        {
            value = 0;

            if (raw is double) { value = (double)raw; return true; }
            if (raw is float) { value = (float)raw; return true; }
            if (raw is bool) { value = ((bool)raw) ? 1 : 0; return true; }
            if (raw is int) { value = (int)raw; return true; }
            if (raw is long) { value = (long)raw; return true; }
            if (raw is short) { value = (short)raw; return true; }
            if (raw is byte) { value = (byte)raw; return true; }

            try
            {
                value = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                return !double.IsNaN(value) && !double.IsInfinity(value);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void SafeDisconnect()
        {
            if (_group != null) _group = null;
            if (_opc != null)
            {
                try { _opc.Dispose(); }
                catch (Exception ex) { Log.Warn("Ошибка отключения OPC: " + ex.Message); }
                _opc = null;
            }

            _connected = false;

            // Значения оставляем, но помечаем недостоверными: UI/health покажут,
            // что данные устарели, вместо тихого "всё хорошо".
            lock (_dataLock)
            {
                foreach (KeyValuePair<string, TagValue> pair in _values)
                {
                    if (pair.Value != null) pair.Value.Quality = TagQuality.Bad;
                }
            }
        }

        private void SetError(string message)
        {
            _lastError = message ?? "";
        }

        private void RaiseChanged()
        {
            Action handler = Changed;
            if (handler == null) return;

            try { handler(); }
            catch (Exception ex) { Log.Error("Ошибка обработчика Changed", ex); }
        }
    }
}
