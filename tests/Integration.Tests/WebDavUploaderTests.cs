using ScreenObserver.Core.Upload;
using Xunit;

namespace ScreenObserver.Integration.Tests;

public class WebDavUploaderTests : IDisposable
{
    private readonly FakeDavServer _server = new();
    private readonly string _localRoot = Path.Combine(Path.GetTempPath(), "so-davup-" + Guid.NewGuid().ToString("N"));

    public WebDavUploaderTests()
    {
        Directory.CreateDirectory(_localRoot);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_localRoot, true); } catch { /* best effort */ }
    }

    private string WriteLocalFile(string name, int size)
    {
        var path = Path.Combine(_localRoot, name);
        var data = new byte[size];
        new Random(42).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static UploadTask MakeTask(string relativePath, string absolutePath, long bytes) => new(
        Id: 1,
        RelativePath: relativePath,
        AbsolutePath: absolutePath,
        Bytes: bytes,
        State: UploadState.Pending,
        Attempts: 0,
        LastError: null,
        QueuedAt: DateTime.UtcNow,
        UploadedAt: null,
        FileSha256: null);

    [Fact]
    public async Task PutFileAsync_UploadsAndAutoCreatesDirectories()
    {
        var local = WriteLocalFile("seg.mp4", 200_000);
        using var uploader = new WebDavUploader(_server.BaseUrl, "user", "pass");
        var task = MakeTask("20261212/segments/seg.mp4", local, new FileInfo(local).Length);

        await uploader.PutFileAsync(task, CancellationToken.None);

        // The server auto-created directories and stored identical bytes.
        var stored = _server.StoredPath("20261212/segments/seg.mp4");
        Assert.True(File.Exists(stored), "server should have stored the file");
        Assert.Equal(File.ReadAllBytes(local), File.ReadAllBytes(stored));
    }

    [Fact]
    public async Task PutFileAsync_VerifiesSizeAndThrowsOnMismatch()
    {
        var local = WriteLocalFile("seg.mp4", 10_000);
        _server.LieAboutSize = 10_001;
        using var uploader = new WebDavUploader(_server.BaseUrl, "user", "pass");
        var task = MakeTask("day/seg.mp4", local, new FileInfo(local).Length);

        await Assert.ThrowsAsync<WebDavException>(() => uploader.PutFileAsync(task, CancellationToken.None));
    }

    [Fact]
    public async Task PutFileAsync_ThrowsOnMissingLocalFile()
    {
        using var uploader = new WebDavUploader(_server.BaseUrl, "user", "pass");
        var task = MakeTask("day/none.mp4", Path.Combine(_localRoot, "none.mp4"), 5);

        await Assert.ThrowsAsync<FileNotFoundException>(() => uploader.PutFileAsync(task, CancellationToken.None));
    }

    [Fact]
    public async Task PutFileAsync_RejectsBadCredentials()
    {
        _server.Username = "alice";
        _server.Password = "s3cret";
        var local = WriteLocalFile("seg.mp4", 100);
        using var uploader = new WebDavUploader(_server.BaseUrl, "alice", "wrong");
        var task = MakeTask("day/seg.mp4", local, new FileInfo(local).Length);

        await Assert.ThrowsAsync<WebDavException>(() => uploader.PutFileAsync(task, CancellationToken.None));
    }
}
