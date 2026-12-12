using System.IO;
namespace Reviewer;

/// <summary>
/// Locate the data root: --root wins (dev/testing), then the installed layout
/// %LocalAppData%\{identity}\data with identity from --identity or detected from
/// the host exe sitting beside Reviewer.exe.
/// </summary>
public static class ReviewerOptions
{
    public static (string dataRoot, string identity) Parse(string[] args)
    {
        string? root = null;
        var identity = DetectIdentity();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--root" or "-r" && i + 1 < args.Length) root = args[++i];
            else if (args[i] is "--identity" or "-i" && i + 1 < args.Length) identity = args[++i];
        }
        if (root is null)
        {
            root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                identity, "data");
        }
        return (root, identity);
    }

    private static string DetectIdentity()
    {
        try
        {
            var fixedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "reviewer.exe", "soctl.exe", "nxenc.exe", "nxprobe.exe", "createdump.exe" };
            var host = Directory.GetFiles(AppContext.BaseDirectory, "*.exe")
                .Where(f => !fixedNames.Contains(Path.GetFileName(f)))
                .OrderByDescending(f => new FileInfo(f).Length)
                .FirstOrDefault();
            return host is null ? "ScreenObserver" : Path.GetFileNameWithoutExtension(host);
        }
        catch { return "ScreenObserver"; }
    }
}
