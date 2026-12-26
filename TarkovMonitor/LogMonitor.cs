using System.Text;

namespace TarkovMonitor
{
    internal class LogMonitor
    {
        public string Path { get; set; }
        public GameLogType Type { get; set; }
        public event EventHandler InitialReadComplete;
        public event EventHandler<NewLogDataEventArgs> NewLogData;
        public event EventHandler<ExceptionEventArgs> Exception;
        private bool cancel;
        private const int ReadBufferSize = 64 * 1024;

        public LogMonitor(string path, GameLogType logType)
        {
            Path = path;
            Type = logType;
            cancel = false;
        }

        public async Task Start()
        {
            await Task.Run(() =>
            {
                long fileBytesRead = 0;
                if (Type != GameLogType.Application)
                {
                    try
                    {
                        // Use a shared FileStream instead of FileInfo.Length because Windows NTFS
                        // can report stale cached directory sizes while EFT holds the file open.
                        using var initialStream = new FileStream(this.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        fileBytesRead = initialStream.Length;
                        InitialReadComplete?.Invoke(this, new());
                    }
                    catch (Exception ex)
                    {
                        Exception?.Invoke(this, new(ex, $"getting initial {this.Type} log data size"));
                        Thread.Sleep(5000);
                        Start();
                        return;
                    }
                }

                var buffer = new byte[ReadBufferSize];
                while (true)
                {
                    if (cancel) break;
                    try
                    {
                        using var fs = new FileStream(this.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var fileSize = fs.Length;
                        if (fileSize > fileBytesRead)
                        {
                            fs.Seek(fileBytesRead, SeekOrigin.Begin);
                            using var payload = new MemoryStream((int)Math.Min(fileSize - fileBytesRead, int.MaxValue));
                            var newBytesRead = 0L;
                            int bytesRead;
                            while ((bytesRead = fs.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                payload.Write(buffer, 0, bytesRead);
                                newBytesRead += bytesRead;
                            }
                            var text = Encoding.UTF8.GetString(payload.GetBuffer(), 0, (int)payload.Length);
                            var isInitialRead = fileBytesRead == 0;
                            fileBytesRead += newBytesRead;
                            NewLogData?.Invoke(this, new NewLogDataEventArgs { Type = this.Type, Data = text, InitialRead = isInitialRead });
                            if (isInitialRead)
                            {
                                InitialReadComplete?.Invoke(this, new());
                            }
                        }
                    }
                    catch (Exception ex) {
                        //System.Diagnostics.Debug.WriteLine($"Error reading {this.Type} log: {ex}");
                        Exception?.Invoke(this, new(ex, $"reading {this.Type} log data"));
                    }

                    Thread.Sleep(Type == GameLogType.Output ? 250 : 1000);
                }
            });
        }
        public void Stop()
        {
            cancel = true;
        }
	}
	public class NewLogDataEventArgs : EventArgs
	{
		public GameLogType Type { get; set; }
		public string Data { get; set; }
        public bool InitialRead { get; set; }
	}
}
