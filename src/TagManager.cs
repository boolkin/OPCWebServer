using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace OPCWebServer
{
    /// <summary>
    /// Список тегов: дерево сервера, фильтр, добавление.
    /// Никакой привязки к таблице здесь нет — таблицу полностью пересобирает
    /// MainForm после каждого изменения. Так не бывает рассинхронизации
    /// между списком и тем, что видно на экране.
    /// </summary>
    public sealed class TagManager
    {
        private List<string> _serverTags = new List<string>();
        private List<TagConfig> _tags;

        public TagManager(List<TagConfig> tags)
        {
            _tags = tags ?? new List<TagConfig>();
        }

        public int ServerTagCount { get { return _serverTags.Count; } }

        public void SetServerTags(List<string> tags)
        {
            _serverTags = tags ?? new List<string>();
        }

        public void UpdateReferences(List<TagConfig> tags)
        {
            _tags = tags ?? new List<TagConfig>();
        }

        public void Filter(ListBox listBox, string filter)
        {
            if (listBox == null) return;

            listBox.BeginUpdate();
            try
            {
                listBox.Items.Clear();
                if (_serverTags.Count == 0) return;

                bool hasFilter = !string.IsNullOrEmpty(filter);
                for (int i = 0; i < _serverTags.Count; i++)
                {
                    string tag = _serverTags[i];
                    if (hasFilter && tag.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    listBox.Items.Add(tag);
                }
            }
            finally
            {
                listBox.EndUpdate();
            }
        }

        /// <summary>Добавляет тег. Возвращает false, если он уже есть.</summary>
        public bool AddTag(string address)
        {
            if (string.IsNullOrEmpty(address)) return false;

            address = address.Trim();
            if (address.Length == 0) return false;

            for (int i = 0; i < _tags.Count; i++)
            {
                if (_tags[i] != null && string.Equals(_tags[i].Address, address, StringComparison.Ordinal)) return false;
            }

            TagConfig tag = new TagConfig();
            tag.Address = address;
            tag.DataType = "float";
            tag.Multiplier = 1;
            tag.Offset = 0;
            tag.Invert = false;
            tag.UdpSend = false;

            _tags.Add(tag);
            Renumber();
            return true;
        }

        public bool RemoveAt(int index)
        {
            if (index < 0 || index >= _tags.Count) return false;
            _tags.RemoveAt(index);
            Renumber();
            return true;
        }

        /// <summary>Id всегда 1..N — никаких дыр и дублей.</summary>
        public void Renumber()
        {
            for (int i = 0; i < _tags.Count; i++)
            {
                if (_tags[i] != null) _tags[i].Id = i + 1;
            }
        }

        public List<TagConfig> Tags
        {
            get { return _tags; }
        }
    }
}
