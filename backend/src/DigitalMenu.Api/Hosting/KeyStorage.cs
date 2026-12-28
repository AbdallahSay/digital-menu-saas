using Microsoft.AspNetCore.DataProtection;

namespace DigitalMenu.Api.Hosting;

/// <summary>
/// The keys behind session cookies, CSRF tokens and setup links. They must outlive a release: a new
/// key set signs everyone out and voids open setup links. Whoever reads them can forge a session.
/// </summary>
public static class KeyStorage
{
    public const string Setting = "DataProtection:KeysPath";

    public static void AddMenuKeyStorage(this WebApplicationBuilder builder)
    {
        // A fixed name. The default is the content root, which changes with every release folder.
        var protection = builder.Services.AddDataProtection().SetApplicationName("DigitalMenu");
        if (Read(builder.Configuration, builder.Environment) is { } directory) protection.PersistKeysToFileSystem(directory);
    }

    /// <summary>
    /// Uses the keys once. The framework only logs a key file it cannot read, so the start would look
    /// healthy while every sign-in fails.
    /// </summary>
    public static void VerifyKeyStorage(this WebApplication app)
    {
        if (app.Environment.IsDevelopment()) return;
        try
        {
            var protector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("DigitalMenu.StartupCheck");
            protector.Unprotect(protector.Protect([1]));
        }
        catch (Exception) { throw Invalid("holds a key file that cannot be read"); }
    }

    private static DirectoryInfo? Read(IConfiguration config, IHostEnvironment environment)
    {
        var path = config[Setting];
        if (string.IsNullOrWhiteSpace(path))
            return environment.IsDevelopment() ? null : throw Invalid("is required outside Development");
        if (!Path.IsPathFullyQualified(path)) throw Invalid("must be an absolute path");
        // Links are followed first: a release is usually reached through one, such as "current".
        var directory = new DirectoryInfo(Resolve(path));
        foreach (var release in new[] { environment.ContentRootPath, AppContext.BaseDirectory }.Select(Resolve))
        {
            if (Path.GetPathRoot(release) == release)
                throw new InvalidOperationException("The working directory must be the application folder, not a filesystem root.");
            if (IsInside(directory.FullName, release)) throw Invalid("must be outside the application folder");
        }
        // Not created here: a mistyped path would silently start a new key set.
        if (!directory.Exists) throw Invalid("must be an existing directory");
        if (!OperatingSystem.IsWindows() && (directory.UnixFileMode & OtherAccounts) != 0)
            throw Invalid("must be accessible to the service account only (mode 0700)");
        // Otherwise the keys would live in memory only, and the problem would show at the next restart.
        try { using (new FileStream(Path.Combine(directory.FullName, ".write-test-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Invalid("must be writable"); }
        return directory;
    }

    private const UnixFileMode OtherAccounts = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>The real path, with a link followed at every level, not only the last.</summary>
    private static string Resolve(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(full) is not { } parent) return full;
        full = Path.Combine(Resolve(parent), Path.GetFileName(full));
        // A link loop does not exist as a directory, so it ends here.
        return Directory.Exists(full) && Directory.ResolveLinkTarget(full, returnFinalTarget: false) is { } target ? Resolve(target.FullName) : full;
    }

    private static bool IsInside(string path, string parent)
    {
        var relative = Path.GetRelativePath(parent, path);
        return relative == "." || !(relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative));
    }

    // Names the setting, not its value: startup errors reach logs.
    private static InvalidOperationException Invalid(string problem) => new($"{Setting} {problem}.");
}
