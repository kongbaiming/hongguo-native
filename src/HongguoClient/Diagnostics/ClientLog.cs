using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace HongguoClient.Diagnostics;

/// <summary>
/// 客户端侧诊断日志。UI 上的状态栏可能被窗口裁掉, 出问题时只有落盘才查得到。
/// 写在数据目录, 与后端日志同处一地。
/// 落盘放到后台线程并批量写: 日志调用方大多在 UI 线程, 每行同步写盘会直接卡界面。
/// </summary>
internal static class ClientLog
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private const int FlushBatch = 64;
    private const int FlushIntervalMs = 250;

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HongguoNative", "data", "client.log");

    private static readonly object Gate = new();
    private static readonly Queue<string> Pending = new();
    private static readonly AutoResetEvent Signal = new(false);
    private static readonly ManualResetEventSlim Idle = new(true);
    private static readonly Regex QuerySecret = new(
        @"([?&](?:api_key|key|token)=)[^&\s]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HexToken = new(
        @"\b[0-9a-fA-F]{32}\b",
        RegexOptions.Compiled);

    static ClientLog()
    {
        var worker = new Thread(WriteLoop) { IsBackground = true, Name = "client-log" };
        worker.Start();
    }

    public static void Write(string message)
    {
        try
        {
            var line = $"{DateTimeOffset.Now:HH:mm:ss.fff} {Sanitize(message)}{Environment.NewLine}";
            lock (Gate)
            {
                Pending.Enqueue(line);
                Idle.Reset();
            }

            Signal.Set();
        }
        catch
        {
            // 日志不能影响主流程
        }
    }

    public static void Error(string context, Exception? error)
        => Write(error is null
            ? $"[error] {context}: (没有异常信息)"
            : $"[error] {context}: {error.GetType().Name}: {error.Message}");

    /// <summary>退出前尽量把队列里的日志落盘。</summary>
    public static void Flush(TimeSpan timeout)
    {
        try
        {
            Signal.Set();
            Idle.Wait(timeout);
        }
        catch
        {
            // 退出路径不抛
        }
    }

    private static string Sanitize(string message)
    {
        var withoutQuerySecrets = QuerySecret.Replace(message, "$1***");
        return HexToken.Replace(withoutQuerySecrets, "<token>");
    }

    private static void WriteLoop()
    {
        var batch = new List<string>(FlushBatch);
        while (true)
        {
            try
            {
                Signal.WaitOne(FlushIntervalMs);
                batch.Clear();
                lock (Gate)
                {
                    while (batch.Count < FlushBatch && Pending.Count > 0)
                    {
                        batch.Add(Pending.Dequeue());
                    }
                }

                if (batch.Count > 0)
                {
                    WriteBatch(batch);
                }

                bool empty;
                lock (Gate)
                {
                    empty = Pending.Count == 0;
                }

                if (empty)
                {
                    Idle.Set();
                }
                else
                {
                    Signal.Set();
                }
            }
            catch
            {
                // 单批写失败不退出线程, 继续处理后续日志
            }
        }
    }

    private static void WriteBatch(List<string> batch)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            var bytes = Encoding.UTF8.GetBytes(string.Concat(batch));
            RotateIfNeeded(bytes.Length);
            using var stream = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(bytes, 0, bytes.Length);
        }
        catch
        {
            // 写盘失败不能影响主流程
        }
    }

    private static void RotateIfNeeded(int incomingBytes)
    {
        try
        {
            if (!File.Exists(LogPath) || new FileInfo(LogPath).Length + incomingBytes <= MaxBytes)
            {
                return;
            }

            var backup = LogPath + ".1";
            if (File.Exists(backup))
            {
                File.Delete(backup);
            }

            File.Move(LogPath, backup);
        }
        catch
        {
            // 轮转失败就继续往后写
        }
    }
}
