using System;
using System.Collections.Generic;
using System.Text;
using Opc;
using Opc.Da;

namespace OPCWebServer
{
    /// <summary>
    /// Обёртка над OPC DA (COM). Все вызовы должны выполняться из одного
    /// COM-инициализированного потока — этим занимаются OpcWorker и OpcBrowser.
    /// </summary>
    public sealed class OpcService : IDisposable
    {
        private Opc.Da.Server _server;
        private Opc.Da.Subscription _group;

        public Opc.Da.Server Server { get { return _server; } }
        public Opc.Da.Subscription Group { get { return _group; } }

        public bool IsConnected
        {
            get { return _server != null && _server.IsConnected; }
        }

        /// <summary>Перечисление локально зарегистрированных OPC DA серверов.</summary>
        public static List<string> GetLocalServers()
        {
            List<string> names = new List<string>();
            OpcCom.ServerEnumerator enumerator = new OpcCom.ServerEnumerator();
            Opc.Server[] servers = enumerator.GetAvailableServers(Opc.Specification.COM_DA_20, "localhost", null);
            if (servers == null) return names;

            for (int i = 0; i < servers.Length; i++)
            {
                if (servers[i] != null && !string.IsNullOrEmpty(servers[i].Name)) names.Add(servers[i].Name);
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        public void Connect(string serverId)
        {
            Disconnect();

            if (string.IsNullOrEmpty(serverId) || serverId.Trim().Length == 0)
                throw new InvalidOperationException("Не задан OPC Server ID.");

            serverId = serverId.Trim();

            Opc.Server found = null;
            Opc.Server[] servers;
            try
            {
                OpcCom.ServerEnumerator enumerator = new OpcCom.ServerEnumerator();
                servers = enumerator.GetAvailableServers(Opc.Specification.COM_DA_20, "localhost", null);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Не удалось получить список OPC серверов: " + ex.Message +
                    ". Проверьте, что OPC Core Components установлены и служба OPC запущена.", ex);
            }

            if (servers != null)
            {
                for (int i = 0; i < servers.Length; i++)
                {
                    if (servers[i] != null && string.Equals(servers[i].Name, serverId, StringComparison.OrdinalIgnoreCase))
                    {
                        found = servers[i];
                        break;
                    }
                }

                // Часто в конфиге указывают ProgID, а сервер возвращает "человеческое" имя.
                if (found == null)
                {
                    for (int i = 0; i < servers.Length; i++)
                    {
                        if (servers[i] == null) continue;
                        string name = servers[i].Name ?? "";
                        if (name.IndexOf(serverId, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            found = servers[i];
                            break;
                        }
                    }
                }
            }

            if (found == null)
            {
                StringBuilder available = new StringBuilder();
                if (servers != null)
                {
                    for (int i = 0; i < servers.Length && i < 15; i++)
                    {
                        if (servers[i] == null) continue;
                        if (available.Length > 0) available.Append(", ");
                        available.Append(servers[i].Name);
                    }
                }
                throw new InvalidOperationException(
                    "OPC сервер '" + serverId + "' не найден. Доступные: " +
                    (available.Length == 0 ? "нет" : available.ToString()));
            }

            Opc.Da.Server daServer = found as Opc.Da.Server;
            if (daServer == null)
                throw new InvalidOperationException("'" + serverId + "' не является OPC DA сервером (возможно, это OPC UA/XML DA).");

            daServer.Connect();
            _server = daServer;
        }

        /// <summary>
        /// Создаёт группу и добавляет в неё теги. Ошибки по отдельным тегам
        /// складываются в <paramref name="errors"/>, а не игнорируются.
        /// </summary>
        public Opc.Da.Subscription CreateSubscription(string[] addresses, int updateRateMs, List<string> errors)
        {
            if (_server == null || !_server.IsConnected)
                throw new InvalidOperationException("OPC сервер не подключён.");

            RemoveSubscription();

            Opc.Da.SubscriptionState state = new Opc.Da.SubscriptionState();
            state.Name = "OPCWebServer_" + DateTime.Now.Ticks.ToString();
            state.UpdateRate = updateRateMs;
            state.Active = true;

            Opc.Da.ISubscription created = _server.CreateSubscription(state);
            Opc.Da.Subscription subscription = created as Opc.Da.Subscription;
            if (subscription == null)
                throw new InvalidOperationException("OPC сервер не поддерживает подписки (IOPCItemMgt).");

            if (addresses != null && addresses.Length > 0)
            {
                Opc.Da.Item[] items = new Opc.Da.Item[addresses.Length];
                for (int i = 0; i < addresses.Length; i++)
                {
                    items[i] = new Opc.Da.Item();
                    items[i].ItemName = addresses[i];
                    items[i].Active = true;
                }

                Opc.Da.ItemResult[] results = subscription.AddItems(items);
                if (results != null && errors != null)
                {
                    for (int i = 0; i < results.Length && i < addresses.Length; i++)
                    {
                        if (results[i] == null || results[i].ResultID != Opc.ResultID.S_OK)
                        {
                            string resultId = (results[i] == null) ? "нет результата" : results[i].ResultID.ToString();
                            errors.Add(addresses[i] + " — " + resultId);
                        }
                    }
                }
            }

            _group = subscription;
            return subscription;
        }

        public Opc.Da.ItemValueResult[] ReadGroup()
        {
            if (_group == null) return null;
            return _group.Read(_group.Items);
        }

        public List<Opc.Da.BrowseElement> Browse(Opc.ItemIdentifier parent, List<string> errors)
        {
            List<Opc.Da.BrowseElement> result = new List<Opc.Da.BrowseElement>();
            if (_server == null || !_server.IsConnected) return result;

            try
            {
                BrowseFilters filters = new BrowseFilters();
                filters.BrowseFilter = browseFilter.all;
                BrowsePosition position = null;
                Opc.Da.BrowseElement[] elements = _server.Browse(parent, filters, out position);
                if (elements != null) result.AddRange(elements);
            }
            catch (Exception ex)
            {
                if (errors != null) errors.Add(ex.Message);
            }

            return result;
        }

        public void RemoveSubscription()
        {
            if (_group == null) return;
            try
            {
                if (_server != null && _server.IsConnected) _server.CancelSubscription(_group);
            }
            catch (Exception ex)
            {
                Log.Warn("Не удалось отменить подписку OPC: " + ex.Message);
            }
            finally
            {
                try { _group.Dispose(); }
                catch (Exception) { }
                _group = null;
            }
        }

        public void Disconnect()
        {
            RemoveSubscription();
            if (_server != null)
            {
                try
                {
                    if (_server.IsConnected) _server.Disconnect();
                }
                catch (Exception ex)
                {
                    Log.Warn("Ошибка при отключении от OPC: " + ex.Message);
                }
                finally
                {
                    _server = null;
                }
            }
        }

        public void Dispose()
        {
            Disconnect();
        }
    }
}
