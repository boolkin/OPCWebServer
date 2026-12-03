using System;
using System.Net;
using System.Net.Sockets;

namespace OPCWebServer
{
    /// <summary>
    /// Отправка бинарного пакета по UDP (float32, little-endian, порядок = порядок
    /// тегов с UdpSend). Формат намеренно не изменён, чтобы не сломать приёмник.
    ///
    /// Исправлено: раньше IP парсился в конструкторе ещё до проверки Enabled,
    /// и опечатка в адресе не давала запуститься вообще ничему.
    /// </summary>
    public sealed class UdpService : IDisposable
    {
        private readonly object _sync = new object();
        private readonly UdpClient _client;
        private readonly IPEndPoint _remote;
        private readonly bool _enabled;
        private bool _disposed;
        private DateTime _lastErrorLogUtc = DateTime.MinValue;
        private int _errorCount;

        private UdpService(UdpClient client, IPEndPoint remote, bool enabled)
        {
            _client = client;
            _remote = remote;
            _enabled = enabled;
        }

        public bool IsEnabled { get { return _enabled; } }
        public int ErrorCount { get { return _errorCount; } }

        /// <summary>Возвращает null, если UDP выключен или настройки некорректны (ошибка в error).</summary>
        public static UdpService Create(UdpSettings settings, out string error)
        {
            error = null;
            if (settings == null || !settings.Enabled) return null;

            IPAddress address;
            if (string.IsNullOrEmpty(settings.RemoteIp) || !IPAddress.TryParse(settings.RemoteIp.Trim(), out address))
            {
                error = "UDP: некорректный IP-адрес '" + (settings.RemoteIp ?? "") + "'. Отправка UDP отключена.";
                return null;
            }

            try
            {
                UdpClient client = new UdpClient();
                client.EnableBroadcast = true;
                IPEndPoint remote = new IPEndPoint(address, settings.RemotePort);
                return new UdpService(client, remote, true);
            }
            catch (Exception ex)
            {
                error = "UDP: не удалось создать сокет: " + ex.Message;
                return null;
            }
        }

        public void Send(byte[] data)
        {
            if (!_enabled || data == null || data.Length == 0) return;

            lock (_sync)
            {
                if (_disposed) return;
                try
                {
                    _client.Send(data, data.Length, _remote);
                }
                catch (Exception ex)
                {
                    _errorCount++;
                    // Не засоряем лог на каждом тике: не чаще одного раза в минуту.
                    if ((DateTime.UtcNow - _lastErrorLogUtc).TotalSeconds > 60)
                    {
                        _lastErrorLogUtc = DateTime.UtcNow;
                        Log.Warn("UDP: ошибка отправки на " + _remote + ": " + ex.Message +
                                 " (всего ошибок: " + _errorCount + ")");
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                try { _client.Close(); }
                catch (Exception) { }
                try { _client.Dispose(); }
                catch (Exception) { }
            }
        }
    }
}
