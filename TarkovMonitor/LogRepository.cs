using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TarkovMonitor
{
    // An Event Delegate and Arguments for when a new event is added to the LogRepository
    public delegate void NewLogLine(object source, NewLogLineArgs e);

    public class NewLogLineArgs : EventArgs
    {
        private string type;
        public NewLogLineArgs(string Type)
        {
            type = Type;
        }
    }

    internal class LogRepository
    {
        public event NewLogLine newLog = delegate { };
        private readonly List<LogLine> logs = new();
        private readonly object logsLock = new();

        public (LogLine[] Entries, int NewestIndex) GetLogPage(string query, int skip, int limit, int? newestIndex)
        {
            var matches = new List<LogLine>(limit);
            int startIndex;
            lock (logsLock)
            {
                startIndex = newestIndex ?? logs.Count - 1;
                for (var index = startIndex; index >= 0 && matches.Count < limit; index--)
                {
                    var entry = logs[index];
                    if (query.Length > 0 &&
                        !entry.Type.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                        !entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (skip > 0)
                    {
                        skip--;
                    }
                    else
                    {
                        matches.Add(entry);
                    }
                }
            }

            return (matches.ToArray(), startIndex);
        }

        public void AddLog(LogLine message)
        {
            lock (logsLock)
            {
                logs.Add(message);
            }
            newLog(this, new NewLogLineArgs(message.Type));
        }

        public void AddLog(string message, string? type = null) => AddLog(new LogLine(message, type));
    }
}
