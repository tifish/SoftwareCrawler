using SoftwareCrawler;

namespace SoftwareCrawler.Tests;

/// <summary>
/// The second download directory gets a copy of a file that is already in the
/// first. Same length means that copy already happened; a drifted timestamp
/// must not make the pipeline overwrite a file something else has open.
/// </summary>
public class CopyFileIfChangedTests : IDisposable
{
    private readonly string _folder = Path.Combine(
        Path.GetTempPath(),
        "SoftwareCrawler.Tests",
        Guid.NewGuid().ToString("N")
    );

    public CopyFileIfChangedTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch
        {
            // A leftover temp folder is not worth failing a test over.
        }
        GC.SuppressFinalize(this);
    }

    private string Write(string name, byte[] content, DateTime? writtenAt = null)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, content);
        if (writtenAt.HasValue)
            File.SetLastWriteTime(path, writtenAt.Value);
        return path;
    }

    [Fact]
    public async Task SameLengthWithADifferentTimestampIsLeftAlone()
    {
        var sourceTime = new DateTime(2026, 11, 24, 1, 46, 58);
        var targetTime = new DateTime(2026, 11, 26, 20, 10, 6);
        var source = Write("source.exe", [1, 2, 3, 4], sourceTime);
        var target = Write("target.exe", [9, 9, 9, 9], targetTime);
        var before = File.GetLastWriteTime(target);

        var copied = await DownloadPipeline.CopyFileIfChanged(source, target);

        Assert.False(copied);
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, File.ReadAllBytes(target));
        Assert.Equal(before, File.GetLastWriteTime(target));
    }

    [Fact]
    public async Task SameLengthIsLeftAloneEvenWhenTheTargetIsLocked()
    {
        var source = Write("source.exe", [1, 2, 3, 4]);
        var target = Write("target.exe", [1, 2, 3, 4], new DateTime(2026, 11, 26, 20, 10, 6));

        using var locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None);
        var copied = await DownloadPipeline.CopyFileIfChanged(source, target);

        Assert.False(copied);
    }

    [Fact]
    public async Task ADifferentLengthReplacesTheTarget()
    {
        var sourceTime = new DateTime(2026, 11, 24, 1, 46, 58);
        var source = Write("source.exe", [1, 2, 3, 4, 5], sourceTime);
        var target = Write("target.exe", [9, 9], new DateTime(2026, 11, 26, 20, 10, 6));

        var copied = await DownloadPipeline.CopyFileIfChanged(source, target);

        Assert.True(copied);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, File.ReadAllBytes(target));
        Assert.Equal(File.GetLastWriteTime(source), File.GetLastWriteTime(target));
    }

    [Fact]
    public async Task AnEmptyFileStillFollowsTheTimestamp()
    {
        var source = Write("source.bin", [], new DateTime(2026, 11, 24, 1, 46, 58));
        var target = Write("target.bin", [], new DateTime(2026, 11, 26, 20, 10, 6));

        var copied = await DownloadPipeline.CopyFileIfChanged(source, target);

        Assert.True(copied);
        Assert.Equal(File.GetLastWriteTime(source), File.GetLastWriteTime(target));
    }
}
