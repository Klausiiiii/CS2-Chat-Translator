using System.Text;
using CS2ChatTranslator.Models;

namespace CS2ChatTranslator.Services;

public static class ChatLogBackfill
{
    public static (IReadOnlyList<ChatMessage> Messages, long EndOffset) Read(string path, int maxCount)
    {
        if (maxCount <= 0)
        {
            return (Array.Empty<ChatMessage>(), SafeLength(path));
        }

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var recent = new Queue<ChatMessage>(maxCount);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (ChatLineParser.TryParse(line, out var msg) && msg is not null)
                {
                    recent.Enqueue(msg);
                    if (recent.Count > maxCount) recent.Dequeue();
                }
            }

            var endOffset = stream.Length;
            return (recent.ToArray(), endOffset);
        }
        catch
        {
            return (Array.Empty<ChatMessage>(), 0L);
        }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0L; }
    }
}
