using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace OPCWebServer
{
    /// <summary>
    /// Инициализация COM на рабочих потоках. Все обращения к OPC идут
    /// из одного выделенного потока (MTA), поэтому здесь только обёртки.
    /// </summary>
    public static class Com
    {
        private const uint CoInitMultithreaded = 0x0;

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        /// <summary>Возвращает true, если этот поток нужно освобождать через Uninitialize.</summary>
        public static bool Initialize()
        {
            int hr = CoInitializeEx(IntPtr.Zero, CoInitMultithreaded);
            // S_OK = 0, S_FALSE = 1 (уже инициализирован), RPC_E_CHANGED_MODE = 0x80010106
            if (hr == 0) return true;
            if (hr == 1) return false;
            if (hr == unchecked((int)0x80010106))
                throw new InvalidOperationException("Поток уже инициализирован в другом режиме COM (STA).");

            Marshal.ThrowExceptionForHR(hr);
            return false;
        }

        public static void Uninitialize()
        {
            try { CoUninitialize(); }
            catch (Exception) { }
        }
    }

    public enum ServerState
    {
        Stopped,
        Starting,
        Running,
        Stopping,
        Faulted
    }

    public enum TagQuality
    {
        Unknown,
        Good,
        Bad
    }

    public class AppConfig
    {
        public int Version { get; set; }
        public OpcSettings OpcSettings { get; set; }
        public WebSettings WebSettings { get; set; }
        public UdpSettings UdpSettings { get; set; }
        public List<TagConfig> Tags { get; set; }

        public AppConfig()
        {
            Version = 1;
            OpcSettings = new OpcSettings();
            WebSettings = new WebSettings();
            UdpSettings = new UdpSettings();
            Tags = new List<TagConfig>();
        }
    }

    public class OpcSettings
    {
        public string AppName { get; set; }
        public string ServerId { get; set; }
        public int RefreshRateMs { get; set; }

        public OpcSettings()
        {
            AppName = "OPC Web";
            ServerId = "Graybox.Simulator";
            RefreshRateMs = 2000;
        }
    }

    public class WebSettings
    {
        public bool Enabled { get; set; }
        public int Port { get; set; }
        public string StaticFolder { get; set; }
        /// <summary>"*" — все интерфейсы (нужен urlacl), "localhost" — только локально.</summary>
        public string BindHost { get; set; }
        /// <summary>Разрешённый Origin для CORS, "*" — любой.</summary>
        public string AllowedOrigin { get; set; }
        /// <summary>PBKDF2-хеш пароля редактора. Пустая строка — /api/save без пароля.</summary>
        public string EditorPasswordHash { get; set; }
        /// <summary>Срок жизни токена редактора, минуты.</summary>
        public int AuthTokenMinutes { get; set; }

        public WebSettings()
        {
            Enabled = true;
            Port = 8085;
            StaticFolder = "wwwroot";
            BindHost = "*";
            AllowedOrigin = "*";
            // Пароль по умолчанию — 12345 (как и раньше), но теперь хранится
            // хешем и проверяется на сервере. Смените его в настройках программы.
            EditorPasswordHash = "pbkdf2$100000$MLcmE3N9/+BcJ7Fw0Vx44g==$0hFPEV8yUEoOKmnKf+PaqxOar66kfp49LDNI82j8dyY=";
            AuthTokenMinutes = 480;
        }
    }

    public class UdpSettings
    {
        public bool Enabled { get; set; }
        public string RemoteIp { get; set; }
        public int RemotePort { get; set; }

        public UdpSettings()
        {
            Enabled = true;
            RemoteIp = "127.0.0.1";
            RemotePort = 3310;
        }
    }

    public class TagConfig
    {
        public int Id { get; set; }
        public string Address { get; set; }
        /// <summary>float | bool | text</summary>
        public string DataType { get; set; }
        public double Multiplier { get; set; }
        public double Offset { get; set; }
        public bool Invert { get; set; }
        public bool UdpSend { get; set; }

        public TagConfig()
        {
            Address = "";
            DataType = "float";
            // ВАЖНО: было 0. Если в config.json не указать Multiplier, все значения
            // превращались в 0. Теперь по умолчанию множитель 1.
            Multiplier = 1;
            Offset = 0;
        }

        public static bool IsValidDataType(string type)
        {
            return type == "float" || type == "bool" || type == "text";
        }
    }

    /// <summary>Текущее значение тега. Обновляется из потока OPC.</summary>
    public class TagValue
    {
        public string Address { get; set; }
        public object Value { get; set; }
        public TagQuality Quality { get; set; }
        public DateTime ReceivedUtc { get; set; }

        public TagValue()
        {
            Address = "";
            Quality = TagQuality.Unknown;
        }
    }

    /// <summary>Описание состояния для /api/health.</summary>
    public class HealthInfo
    {
        public ServerState State;
        public bool WebListening;
        public bool OpcConnected;
        public DateTime LastUpdateUtc;
        public long Updates;
        public int Tags;
        public long Requests;
        public long WebErrors;
        public string LastError;
    }
}
