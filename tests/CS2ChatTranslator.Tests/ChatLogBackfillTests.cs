using System.Text;
using CS2ChatTranslator.Services;

namespace CS2ChatTranslator.Tests;

public class ChatLogBackfillTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(),
        $"cs2-backfill-test-{Guid.NewGuid():N}.log");

    public void Dispose()
    {
        try { File.Delete(_path); } catch { }
    }

    [Fact]
    public void Read_ReturnsLastN_WhenMoreThanN()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 10; i++) sb.Append($"[ALL] P{i}: msg{i}\n");
        File.WriteAllText(_path, sb.ToString(), Encoding.UTF8);

        var (messages, _) = ChatLogBackfill.Read(_path, 3);

        Assert.Equal(3, messages.Count);
        Assert.Equal("msg7", messages[0].Original);
        Assert.Equal("msg8", messages[1].Original);
        Assert.Equal("msg9", messages[2].Original);
    }

    [Fact]
    public void Read_ReturnsAll_WhenFewerThanN()
    {
        File.WriteAllText(_path, "[ALL] A: one\n[CT] B: two\n", Encoding.UTF8);

        var (messages, _) = ChatLogBackfill.Read(_path, 30);

        Assert.Equal(2, messages.Count);
        Assert.Equal("one", messages[0].Original);
        Assert.Equal("two", messages[1].Original);
    }

    [Fact]
    public void Read_IgnoresNonChatLines()
    {
        File.WriteAllText(_path,
            "[RenderSystem] init\n[ALL] A: hi\nrandom noise\n[Client] tick\n",
            Encoding.UTF8);

        var (messages, _) = ChatLogBackfill.Read(_path, 30);

        Assert.Single(messages);
        Assert.Equal("hi", messages[0].Original);
    }

    [Fact]
    public void Read_MaxCountZero_ReturnsEmptyAndFileLength()
    {
        File.WriteAllText(_path, "[ALL] A: hi\n", Encoding.UTF8);
        var len = new FileInfo(_path).Length;

        var (messages, endOffset) = ChatLogBackfill.Read(_path, 0);

        Assert.Empty(messages);
        Assert.Equal(len, endOffset);
    }

    [Fact]
    public void Read_MissingFile_ReturnsEmptyAndZero()
    {
        var (messages, endOffset) = ChatLogBackfill.Read(_path, 30);

        Assert.Empty(messages);
        Assert.Equal(0L, endOffset);
    }

    [Fact]
    public void Read_EndOffset_EqualsFileByteLength()
    {
        // Umlaute → Mehrbyte-UTF-8, Test prüft Byte- nicht Zeichenlänge.
        File.WriteAllText(_path, "[ALL] Ä: grüß dich\n", Encoding.UTF8);
        var len = new FileInfo(_path).Length;

        var (_, endOffset) = ChatLogBackfill.Read(_path, 30);

        Assert.Equal(len, endOffset);
    }
}
