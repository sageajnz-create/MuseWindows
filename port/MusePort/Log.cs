using System.IO;

namespace MusePort;

public static class Log
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusePort", "museport.log");

    static Log()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); } catch { /* ignore */ }
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Bridge(string msg) => Write("BRIDGE", msg);
    public static void Net(string msg) => Write("NET", msg);
    public static void Warn(string msg) => Write("WARN", msg);

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {msg}";
        lock (Gate)
        {
            try { File.AppendAllText(FilePath, line + Environment.NewLine); } catch { /* ignore */ }
        }
        Console.WriteLine(line);
        System.Diagnostics.Debug.WriteLine(line);
    }
}
