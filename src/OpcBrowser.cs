using System;
using System.Collections.Generic;
using System.Threading;

namespace OPCWebServer
{
    /// <summary>
    /// Разовые операции с OPC (перечисление серверов, обход дерева тегов),
    /// которые нельзя делать в UI-потоке: раньше окно замирало на десятки секунд.
    /// Каждая операция выполняется в отдельном COM-потоке с ограничением по времени.
    /// </summary>
    public static class OpcBrowser
    {
        public sealed class BrowseResult
        {
            public List<string> Tags = new List<string>();
            public List<string> Errors = new List<string>();
            public bool TimedOut;
            public bool Canceled;
            public string Error;
        }

        /// <summary>Открывает своё соединение с OPC, обходит дерево и закрывает его.</summary>
        public static BrowseResult BrowseTags(string serverId, int maxTags, int maxDepth, Func<bool> isCanceled, int timeoutMs)
        {
            BrowseResult result = new BrowseResult();

            Thread thread = new Thread(delegate()
            {
                bool comInitialized = false;
                OpcService service = null;
                try
                {
                    comInitialized = Com.Initialize();
                    service = new OpcService();
                    service.Connect(serverId);

                    HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
                    Stack<KeyValuePair<Opc.ItemIdentifier, int>> stack = new Stack<KeyValuePair<Opc.ItemIdentifier, int>>();
                    stack.Push(new KeyValuePair<Opc.ItemIdentifier, int>(null, 0));

                    while (stack.Count > 0)
                    {
                        if (isCanceled != null && isCanceled()) { result.Canceled = true; break; }
                        if (result.Tags.Count >= maxTags) break;

                        KeyValuePair<Opc.ItemIdentifier, int> current = stack.Pop();
                        int depth = current.Value;

                        List<Opc.Da.BrowseElement> elements = service.Browse(current.Key, result.Errors);
                        for (int i = 0; i < elements.Count; i++)
                        {
                            Opc.Da.BrowseElement element = elements[i];
                            if (element == null) continue;

                            if (element.IsItem && !string.IsNullOrEmpty(element.ItemName))
                            {
                                if (result.Tags.Count < maxTags) result.Tags.Add(element.ItemName);
                            }

                            if (!element.HasChildren || depth >= maxDepth) continue;

                            // Защита от зацикливания дерева на кривом сервере.
                            string key = (element.ItemPath ?? "") + "\u0001" + (element.ItemName ?? "");
                            if (!visited.Add(key)) continue;

                            Opc.ItemIdentifier child = new Opc.ItemIdentifier(element.ItemPath, element.ItemName);
                            stack.Push(new KeyValuePair<Opc.ItemIdentifier, int>(child, depth + 1));
                        }
                    }

                    result.Tags.Sort(StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex)
                {
                    result.Error = ex.Message;
                }
                finally
                {
                    if (service != null)
                    {
                        try { service.Dispose(); }
                        catch (Exception) { }
                    }
                    if (comInitialized) Com.Uninitialize();
                }
            });

            thread.IsBackground = true;
            thread.Name = "OPC-Browse";

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                return result;
            }

            if (!thread.Join(timeoutMs))
            {
                // Поток останется фоновым и не помешает закрытию программы.
                result.TimedOut = true;
                result.Error = "OPC не ответил за " + (timeoutMs / 1000) + " с.";
            }

            return result;
        }

        /// <summary>Список локальных OPC серверов (с таймаутом, чтобы не вешать окно).</summary>
        public static List<string> GetLocalServers(int timeoutMs, out string error)
        {
            List<string> servers = null;
            string failure = null;

            Thread thread = new Thread(delegate()
            {
                bool comInitialized = false;
                try
                {
                    comInitialized = Com.Initialize();
                    servers = OpcService.GetLocalServers();
                }
                catch (Exception ex)
                {
                    failure = ex.Message;
                }
                finally
                {
                    if (comInitialized) Com.Uninitialize();
                }
            });

            thread.IsBackground = true;
            thread.Name = "OPC-Servers";

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return new List<string>();
            }

            if (!thread.Join(timeoutMs))
            {
                error = "OPC не ответил за " + (timeoutMs / 1000) + " с.";
                return new List<string>();
            }

            error = failure;
            return servers ?? new List<string>();
        }
    }
}
