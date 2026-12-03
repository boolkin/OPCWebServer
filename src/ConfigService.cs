using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace OPCWebServer
{
    /// <summary>
    /// Загрузка/сохранение config.json с валидацией.
    ///
    /// Что изменилось:
    ///  - битый файл больше не "молча съедается": он сохраняется как
    ///    config.json.broken-ДатаВремя, а причина попадает в лог;
    ///  - запись атомарная (temp + replace), чтобы пропадание питания
    ///    в момент сохранения не оставило пустой файл;
    ///  - предыдущая версия уходит в backups\;
    ///  - значения проверяются и приводятся к безопасным диапазонам.
    /// </summary>
    public static class ConfigService
    {
        public sealed class LoadResult
        {
            public AppConfig Config;
            public List<string> Warnings;
            /// <summary>true, если существующий файл был успешно прочитан.</summary>
            public bool Loaded;
        }

        public static LoadResult Load()
        {
            return LoadFromFile(Paths.ConfigPath);
        }

        public static LoadResult LoadFromFile(string path)
        {
            LoadResult result = new LoadResult();
            result.Warnings = new List<string>();

            if (!File.Exists(path))
            {
                Log.Info("Файл настроек не найден, используются значения по умолчанию: " + path);
                result.Config = new AppConfig();
                Normalize(result.Config, result.Warnings);
                // Создаём файл, чтобы его можно было править руками.
                try
                {
                    Save(result.Config, result.Warnings);
                }
                catch (Exception ex)
                {
                    Log.Warn("Не удалось создать файл настроек: " + ex.Message);
                }
                return result;
            }

            try
            {
                string text = Paths.ReadText(path);
                result.Config = FromJson(text);
                Normalize(result.Config, result.Warnings);
                result.Loaded = true;
                Log.Info("Настройки загружены: " + path + " (тегов: " + result.Config.Tags.Count + ")");
            }
            catch (JsonFormatException ex)
            {
                string broken = path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                SafeCopy(path, broken);
                Log.Error("Ошибка разбора " + path + ": " + ex.Message + ". Копия сохранена: " + broken);
                result.Warnings.Add("Файл настроек повреждён: " + ex.Message);
                result.Config = new AppConfig();
                Normalize(result.Config, result.Warnings);
            }
            catch (Exception ex)
            {
                Log.Error("Не удалось прочитать настройки, используются значения по умолчанию", ex);
                result.Warnings.Add("Не удалось прочитать настройки: " + ex.Message);
                result.Config = new AppConfig();
                Normalize(result.Config, result.Warnings);
            }

            return result;
        }

        /// <summary>Сохраняет настройки, предварительно нормализуя их. Возвращает предупреждения.</summary>
        public static List<string> Save(AppConfig config)
        {
            List<string> warnings = new List<string>();
            Save(config, warnings);
            return warnings;
        }

        public static void Save(AppConfig config, List<string> warnings)
        {
            if (config == null) throw new ArgumentNullException("config");

            Normalize(config, warnings);
            string json = ToJson(config);

            string existing = null;
            try
            {
                if (File.Exists(Paths.ConfigPath)) existing = Paths.ReadText(Paths.ConfigPath);
            }
            catch (Exception) { }

            if (existing != null && string.Equals(existing, json, StringComparison.Ordinal))
            {
                Log.Info("config.json не изменился — запись пропущена.");
                return;
            }

            // Предыдущую версию — в backups\, новую — на место.
            string backup = Paths.BackupConfig();
            Paths.WriteAtomic(Paths.ConfigPath, json);

            Log.Info("Настройки сохранены: " + Paths.ConfigPath +
                     (backup != null ? " (предыдущая версия: backups\\" + backup + ")" : ""));
        }

        #region Нормализация

        /// <summary>Проверяет конфиг и исправляет недопустимые значения. Возвращает список предупреждений.</summary>
        public static void Normalize(AppConfig config, List<string> warnings)
        {
            if (warnings == null) warnings = new List<string>();

            if (config.OpcSettings == null) { config.OpcSettings = new OpcSettings(); warnings.Add("Секция OpcSettings отсутствует — взяты значения по умолчанию."); }
            if (config.WebSettings == null) { config.WebSettings = new WebSettings(); warnings.Add("Секция WebSettings отсутствует — взяты значения по умолчанию."); }
            if (config.UdpSettings == null) { config.UdpSettings = new UdpSettings(); warnings.Add("Секция UdpSettings отсутствует — взяты значения по умолчанию."); }

            if (config.OpcSettings.AppName == null) config.OpcSettings.AppName = "OPC Server";
            if (config.OpcSettings.ServerId == null) config.OpcSettings.ServerId = "";

            if (config.OpcSettings.RefreshRateMs < 100)
            {
                warnings.Add("RefreshRateMs < 100: установлено 100 мс.");
                config.OpcSettings.RefreshRateMs = 100;
            }
            if (config.OpcSettings.RefreshRateMs > 600000)
            {
                warnings.Add("RefreshRateMs > 600000: установлено 600000 мс.");
                config.OpcSettings.RefreshRateMs = 600000;
            }

            if (config.WebSettings.Port < 1 || config.WebSettings.Port > 65535)
            {
                warnings.Add("Недопустимый порт Web: установлен 8085.");
                config.WebSettings.Port = 8085;
            }

            if (!string.IsNullOrEmpty(config.WebSettings.StaticFolder) &&
                (config.WebSettings.StaticFolder.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                 config.WebSettings.StaticFolder.IndexOf(':') >= 0 ||
                 config.WebSettings.StaticFolder.IndexOf('\\') >= 0 ||
                 config.WebSettings.StaticFolder.IndexOf('/') >= 0))
            {
                warnings.Add("Недопустимое имя каталога статики: используется wwwroot.");
                config.WebSettings.StaticFolder = "wwwroot";
            }
            if (string.IsNullOrEmpty(config.WebSettings.StaticFolder)) config.WebSettings.StaticFolder = "wwwroot";

            if (string.IsNullOrEmpty(config.WebSettings.BindHost)) config.WebSettings.BindHost = "*";
            if (string.IsNullOrEmpty(config.WebSettings.AllowedOrigin)) config.WebSettings.AllowedOrigin = "*";
            if (config.WebSettings.EditorPasswordHash == null) config.WebSettings.EditorPasswordHash = "";

            if (config.WebSettings.AuthTokenMinutes < 5 || config.WebSettings.AuthTokenMinutes > 10080)
            {
                warnings.Add("AuthTokenMinutes вне диапазона 5..10080: установлено 480.");
                config.WebSettings.AuthTokenMinutes = 480;
            }

            if (config.UdpSettings.RemoteIp == null) config.UdpSettings.RemoteIp = "";
            if (config.UdpSettings.RemotePort < 1 || config.UdpSettings.RemotePort > 65535)
            {
                warnings.Add("Недопустимый порт UDP: установлен 3310.");
                config.UdpSettings.RemotePort = 3310;
            }

            // Теги: убрать пустые и дубли, привести типы и идентификаторы.
            List<TagConfig> normalized = new List<TagConfig>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            int id = 0;

            if (config.Tags == null) config.Tags = new List<TagConfig>();

            for (int i = 0; i < config.Tags.Count; i++)
            {
                TagConfig tag = config.Tags[i];
                if (tag == null) continue;

                tag.Address = (tag.Address ?? "").Trim();
                if (tag.Address.Length == 0)
                {
                    warnings.Add("Пропущен тег без адреса (строка " + (i + 1) + ").");
                    continue;
                }
                if (!seen.Add(tag.Address))
                {
                    warnings.Add("Пропущен дубль тега: " + tag.Address);
                    continue;
                }
                if (!TagConfig.IsValidDataType(tag.DataType))
                {
                    warnings.Add("Тег " + tag.Address + ": неизвестный тип данных '" + tag.DataType + "', используется float.");
                    tag.DataType = "float";
                }

                tag.Id = ++id;
                normalized.Add(tag);
            }

            config.Tags = normalized;
        }

        #endregion

        #region JSON <-> модель

        private static AppConfig FromJson(string text)
        {
            object rootValue = Json.Parse(text);
            Dictionary<string, object> root = Json.AsObject(rootValue);
            if (root == null) throw new FormatException("корневой элемент config.json должен быть объектом");

            AppConfig config = new AppConfig();
            config.Version = Json.GetInt(root, "Version", 1);

            Dictionary<string, object> opc = Json.GetObject(root, "OpcSettings");
            if (opc != null)
            {
                config.OpcSettings.AppName = Json.GetString(opc, "AppName", config.OpcSettings.AppName);
                config.OpcSettings.ServerId = Json.GetString(opc, "ServerId", config.OpcSettings.ServerId);
                config.OpcSettings.RefreshRateMs = Json.GetInt(opc, "RefreshRateMs", config.OpcSettings.RefreshRateMs);
            }

            Dictionary<string, object> web = Json.GetObject(root, "WebSettings");
            if (web != null)
            {
                config.WebSettings.Enabled = Json.GetBool(web, "Enabled", config.WebSettings.Enabled);
                config.WebSettings.Port = Json.GetInt(web, "Port", config.WebSettings.Port);
                config.WebSettings.StaticFolder = Json.GetString(web, "StaticFolder", config.WebSettings.StaticFolder);
                config.WebSettings.BindHost = Json.GetString(web, "BindHost", config.WebSettings.BindHost);
                config.WebSettings.AllowedOrigin = Json.GetString(web, "AllowedOrigin", config.WebSettings.AllowedOrigin);
                config.WebSettings.EditorPasswordHash = Json.GetString(web, "EditorPasswordHash", config.WebSettings.EditorPasswordHash);
                config.WebSettings.AuthTokenMinutes = Json.GetInt(web, "AuthTokenMinutes", config.WebSettings.AuthTokenMinutes);
            }

            Dictionary<string, object> udp = Json.GetObject(root, "UdpSettings");
            if (udp != null)
            {
                config.UdpSettings.Enabled = Json.GetBool(udp, "Enabled", config.UdpSettings.Enabled);
                config.UdpSettings.RemoteIp = Json.GetString(udp, "RemoteIp", config.UdpSettings.RemoteIp);
                config.UdpSettings.RemotePort = Json.GetInt(udp, "RemotePort", config.UdpSettings.RemotePort);
            }

            List<object> tags = Json.GetArray(root, "Tags");
            if (tags != null)
            {
                for (int i = 0; i < tags.Count; i++)
                {
                    Dictionary<string, object> item = Json.AsObject(tags[i]);
                    if (item == null) throw new FormatException("элемент Tags[" + i + "] должен быть объектом");

                    TagConfig tag = new TagConfig();
                    tag.Id = Json.GetInt(item, "Id", 0);
                    tag.Address = Json.GetString(item, "Address", "");
                    tag.DataType = Json.GetString(item, "DataType", "float");
                    tag.Multiplier = Json.GetDouble(item, "Multiplier", 1);
                    tag.Offset = Json.GetDouble(item, "Offset", 0);
                    tag.Invert = Json.GetBool(item, "Invert", false);
                    tag.UdpSend = Json.GetBool(item, "UdpSend", false);
                    config.Tags.Add(tag);
                }
            }

            return config;
        }

        private static string ToJson(AppConfig config)
        {
            JsonObject root = new JsonObject();
            root.Add("Version", config.Version);

            JsonObject opc = new JsonObject();
            opc.Add("AppName", config.OpcSettings.AppName);
            opc.Add("ServerId", config.OpcSettings.ServerId);
            opc.Add("RefreshRateMs", config.OpcSettings.RefreshRateMs);
            root.Add("OpcSettings", opc);

            JsonObject web = new JsonObject();
            web.Add("Enabled", config.WebSettings.Enabled);
            web.Add("Port", config.WebSettings.Port);
            web.Add("StaticFolder", config.WebSettings.StaticFolder);
            web.Add("BindHost", config.WebSettings.BindHost);
            web.Add("AllowedOrigin", config.WebSettings.AllowedOrigin);
            web.Add("EditorPasswordHash", config.WebSettings.EditorPasswordHash);
            web.Add("AuthTokenMinutes", config.WebSettings.AuthTokenMinutes);
            root.Add("WebSettings", web);

            JsonObject udp = new JsonObject();
            udp.Add("Enabled", config.UdpSettings.Enabled);
            udp.Add("RemoteIp", config.UdpSettings.RemoteIp);
            udp.Add("RemotePort", config.UdpSettings.RemotePort);
            root.Add("UdpSettings", udp);

            List<object> tags = new List<object>();
            for (int i = 0; i < config.Tags.Count; i++)
            {
                TagConfig tag = config.Tags[i];
                JsonObject item = new JsonObject();
                item.Add("Id", tag.Id);
                item.Add("Address", tag.Address);
                item.Add("DataType", tag.DataType);
                item.Add("Multiplier", tag.Multiplier);
                item.Add("Offset", tag.Offset);
                item.Add("Invert", tag.Invert);
                item.Add("UdpSend", tag.UdpSend);
                tags.Add(item);
            }
            root.Add("Tags", tags);

            return Json.SerializeIndented(root) + Environment.NewLine;
        }

        #endregion

        private static void SafeCopy(string from, string to)
        {
            try { File.Copy(from, to, true); }
            catch (Exception ex) { Log.Warn("Не удалось сохранить копию повреждённого файла: " + ex.Message); }
        }
    }
}
