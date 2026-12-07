using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EveProxy.Core;

// Cross-version wire contract: written by the currently installed desktop app (plan.json) and read by the
// newly extracted staged updater. Property names/types and session markers (plan.json, ready, failed, complete)
// must remain backward-compatible with v0.4.0+ desktop builds.
public sealed record UpdatePlan(int ParentId, long ParentStarted, string InstallDirectory, string SessionDirectory, string Version, bool ResumeService);

public static class UpdatePackage
{
    // This build's own program names (UpdateProduct.Current).
    public static string Executable => UpdateProduct.Current.Executable;
    public static string Updater => UpdateProduct.Current.Updater;
    // The desktop's private .NET runtime folder (AppHostRelativeDotNet in tools/publish-windows.ps1).
    public const string RuntimeFolder = "runtime";
    internal const int MaxFiles = 20000;
    private static readonly TimeSpan DefaultFileRetryWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultRollbackRetryWindow = TimeSpan.FromSeconds(15);
    private static readonly Regex TemporarySuffix = new(@"\.update-[0-9a-f]{32}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool Within(string child, string parent) => Path.GetFullPath(child).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static void NoLinks(string path)
    {
        for (var entry = new DirectoryInfo(Path.GetFullPath(path)); entry != null; entry = entry.Parent)
            if (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("更新路径不能包含目录链接。");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("更新文件不能是链接。");
    }

    // The program an installation holds, under the first known name present: after a rolled-back rename update this
    // is the restored DeepSeekDesktop.exe, not this build's EveProxy.exe.
    public static string? InstalledExecutable(string install) =>
        UpdateProduct.Known.Select(p => Path.Combine(install, p.Executable)).FirstOrDefault(File.Exists);

    public static void ValidateInstall(string target, string session)
    {
        target = Path.GetFullPath(target); session = Path.GetFullPath(session);
        if (Path.GetPathRoot(target) == Path.TrimEndingDirectorySeparator(target) ||
            Directory.Exists(Path.Combine(target, ".git")) || File.Exists(Path.Combine(target, ".git")) ||
            !UpdateProduct.Known.Any(p => File.Exists(Path.Combine(target, p.Executable))) ||
            target.Equals(session, StringComparison.OrdinalIgnoreCase) || Within(target, session) || Within(session, target))
            throw new IOException("请在独立软件目录运行更新；不能更新 Git 工作区、磁盘根目录或覆盖更新缓存。");
        NoLinks(target); NoLinks(session);
    }

    // The full release package: the fallback when a release has no split components, and what users unpack by hand.
    public static void ExtractVerified(string zip, string checksum, Version version, string destination, UpdateProduct? product = null)
    {
        product ??= UpdateProduct.Current;
        string expectedName = product.Package(version) + ".zip";
        string[] hash = File.ReadAllText(checksum).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (hash.Length != 2 || hash[1] != expectedName || hash[0].Length != 64 || !hash[0].All(Uri.IsHexDigit)) throw new InvalidDataException("更新包校验文件格式不正确。");
        using (var file = File.OpenRead(zip))
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(hash[0], StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新包 SHA-256 校验失败，请重新下载。");
        NoLinks(destination);
        if (Directory.Exists(destination)) throw new IOException("更新暂存目录已经存在。");
        using var archive = ZipFile.OpenRead(zip);
        var files = ReadEntries(archive, version, product);
        var names = files.Select(f => f.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string required in new[] { product.Executable, product.Updater, "engine/ds-free-api.exe", "engine-lock.json" })
            if (!names.Contains(required)) throw new InvalidDataException("更新包缺少必要程序文件。");
        if (!names.Any(IsHostResolver)) throw new InvalidDataException("更新包缺少程序运行时。");
        // Validate the whole archive before creating any extracted file.
        Directory.CreateDirectory(destination);
        try
        {
            foreach (var (entry, relative) in files)
            {
                string path = Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                entry.ExtractToFile(path);
            }
        }
        catch { Directory.Delete(destination, true); throw; }
    }

    // One split component of a release. The package must hold exactly the files the release manifest lists for
    // the component, and each file must have the manifest's SHA-256; its files are added to the staging
    // directory, which the other downloaded components share (components never share a path).
    public static void ExtractComponent(string zip, Version version, UpdateComponent component, string destination, UpdateProduct? product = null)
    {
        NoLinks(destination);
        using var archive = ZipFile.OpenRead(zip);
        var files = ReadEntries(archive, version, product ?? UpdateProduct.Current);
        if (files.Count != component.Files.Count || files.Any(f => !component.Files.ContainsKey(f.Relative)))
            throw new InvalidDataException("更新组件与更新清单不一致。");
        // Validate the whole package before creating any extracted file. Contents are hashed while extracting, and an
        // entry may not expand beyond the size its header declared (the declared sizes are bounded by ReadEntries).
        // On any failure, the files this call wrote are deleted, so the staging directory holds only verified files.
        Directory.CreateDirectory(destination);
        byte[] buffer = new byte[81920];
        var written = new List<string>();
        try
        {
            foreach (var (entry, relative) in files)
            {
                string path = Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var input = entry.Open();
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                written.Add(path);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long total = 0;
                for (int read; (read = input.Read(buffer, 0, buffer.Length)) > 0;)
                {
                    total += read;
                    if (total > entry.Length) throw new InvalidDataException("更新组件解压大小与声明不符。");
                    digest.AppendData(buffer, 0, read); output.Write(buffer, 0, read);
                }
                if (total != entry.Length) throw new InvalidDataException("更新组件解压大小与声明不符。");
                if (!Convert.ToHexString(digest.GetHashAndReset()).Equals(component.Files[relative], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新组件 SHA-256 校验失败，请重新下载。");
            }
        }
        catch
        {
            foreach (string path in written) TryDeleteQuietly(path);
            throw;
        }
    }

    // Every file entry of a release archive, by '/'-separated path relative to the package folder.
    private static List<(ZipArchiveEntry Entry, string Relative)> ReadEntries(ZipArchive archive, Version version, UpdateProduct product)
    {
        string prefix = product.Package(version) + "/";
        var files = new List<(ZipArchiveEntry Entry, string Relative)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        if (archive.Entries.Count > MaxFiles) throw new InvalidDataException("更新包文件数量异常。");
        foreach (var entry in archive.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新包包含非预期目录或链接。");
            string relative = name[prefix.Length..].TrimEnd('/');
            if (relative.Length == 0) continue;
            CheckRelative(relative);
            if (name.EndsWith('/')) continue;
            if (!names.Add(relative)) throw new InvalidDataException("更新包包含重复文件。");
            expanded = checked(expanded + entry.Length);
            if (expanded > 2L * 1024 * 1024 * 1024) throw new InvalidDataException("更新包解压大小异常。");
            files.Add((entry, relative));
        }
        return files;
    }

    // Rejects a '/'-separated relative path that Windows would not keep as written inside the installation.
    public static void CheckRelative(string relative)
    {
        foreach (string part in relative.Split('/'))
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.Any(c => c < 32 || ":<>\"|?*".Contains(c)) ||
                Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException("更新包包含不安全的文件路径。");
    }

    // `runtime/host/fxr/<version>/hostfxr.dll`: the resolver the desktop's application host loads first.
    public static bool IsHostResolver(string relative)
    {
        string[] parts = relative.Split('/');
        return parts.Length == 5 && parts[0].Equals(RuntimeFolder, StringComparison.OrdinalIgnoreCase) && parts[1].Equals("host", StringComparison.OrdinalIgnoreCase) &&
            parts[2].Equals("fxr", StringComparison.OrdinalIgnoreCase) && parts[4].Equals("hostfxr.dll", StringComparison.OrdinalIgnoreCase);
    }

    // Only replace package files; unrelated files and the external DPAPI data directory are preserved.
    // Keep originals until the restarted application confirms that initialization succeeded.
    // A staged private runtime is the complete new runtime: installed runtime files it lacks (another .NET patch's
    // folders) are removed in the same transaction. They are backed up with the originals and deleted before the
    // new version starts, so that it starts and confirms on exactly the staged runtime (the application host would
    // otherwise pick a higher patch it finds), and a rollback restores them.
    public static async Task InstallAsync(string staged, string target, string backup, Func<Task> restart, TimeSpan? retryWindow = null)
    {
        TimeSpan effectiveRetry = retryWindow ?? DefaultFileRetryWindow;
        TimeSpan rollbackRetry = retryWindow ?? DefaultRollbackRetryWindow;
        ValidateInstall(target, Path.GetDirectoryName(staged)!);
        NoLinks(staged); NoLinks(backup);
        if (Directory.Exists(backup)) throw new IOException("更新备份目录已经存在。");
        CleanStaleTemporaries(target);
        var files = new List<string>();
        void Scan(string directory)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                NoLinks(entry);
                if (Directory.Exists(entry)) Scan(entry); else files.Add(Path.GetRelativePath(staged, entry));
            }
        }
        Scan(staged);
        var obsolete = new List<string>();
        var staging = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        void Obsolete(string directory)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                NoLinks(entry);
                if (Directory.Exists(entry)) Obsolete(entry);
                else if (!staging.Contains(Path.GetRelativePath(target, entry))) obsolete.Add(Path.GetRelativePath(target, entry));
            }
        }
        // Folders the package owns whole: the private runtime, and the corresponding source of the app (its project
        // folders changed names with the EveProxy rename). A staged copy replaces the installed one completely.
        var owned = new[] { RuntimeFolder, Path.Combine("source", "src") }.Select(f => Path.Combine(target, f))
            .Where(installed => Directory.Exists(Path.Combine(staged, Path.GetRelativePath(target, installed))) && Directory.Exists(installed)).ToList();
        foreach (string installed in owned) { NoLinks(installed); Obsolete(installed); }
        // An installation published under other names (the DeepSeekDesktop → EveProxy rename) keeps its old programs
        // after the new ones are copied in. Once the staged package brings its own programs, the other names' programs
        // go in the same transaction: backed up first, deleted before the restart, and restored by a rollback.
        var stagedProduct = UpdateProduct.Known.FirstOrDefault(p => staging.Contains(p.Executable));
        if (stagedProduct != null)
            foreach (var other in UpdateProduct.Known.Where(p => p != stagedProduct))
                foreach (string program in new[] { other.Executable, other.Updater })
                {
                    string current = Path.Combine(target, program);
                    NoLinks(current);
                    if (File.Exists(current) && !staging.Contains(program)) obsolete.Add(program);
                }
        var originals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in files)
        {
            string destination = Path.Combine(target, relative); NoLinks(destination);
            if (Directory.Exists(destination)) throw new IOException("更新文件与现有目录冲突。");
            if (File.Exists(destination))
            {
                string saved = Path.Combine(backup, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                await RetryLockAsync(() => File.Copy(destination, saved, true), effectiveRetry, destination);
                File.SetAttributes(saved, FileAttributes.Normal);
                originals.Add(relative);
            }
        }
        foreach (string relative in obsolete)
        {
            string current = Path.Combine(target, relative), saved = Path.Combine(backup, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
            await RetryLockAsync(() => File.Copy(current, saved, true), effectiveRetry, current);
            File.SetAttributes(saved, FileAttributes.Normal);
        }
        var touched = new List<string>();
        var deleted = new List<string>();
        var createdDirectories = new List<string>();
        try
        {
            foreach (string relative in files)
            {
                string destination = Path.Combine(target, relative);
                var missing = new Stack<string>();
                for (string? dir = Path.GetDirectoryName(destination); dir != null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir)) missing.Push(dir);
                foreach (string dir in missing) { Directory.CreateDirectory(dir); createdDirectories.Add(dir); }
                try
                {
                    await ReplaceFileWithRetryAsync(Path.Combine(staged, relative), destination, effectiveRetry);
                    touched.Add(relative);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    string message = IsTransientLock(ex, destination)
                        ? $"无法替换文件 {relative}（可能正被资源管理器或安全软件占用）：{ex.Message}"
                        : $"无法更新文件 {relative}：{ex.Message}";
                    throw new IOException(message, ex);
                }
            }
            foreach (string relative in obsolete)
            {
                string current = Path.Combine(target, relative);
                try
                {
                    await RetryLockAsync(() => { if (File.Exists(current)) File.Delete(current); }, effectiveRetry, current);
                    deleted.Add(relative);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"无法删除旧文件 {relative}：{ex.Message}", ex);
                }
            }
            // Folders emptied by those deletions go too (best effort); restoring a file recreates its folder.
            foreach (string dir in deleted.Select(r => Path.GetDirectoryName(Path.Combine(target, r))!).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(d => d.Length))
                for (string? current = dir; current != null && owned.Any(o => Within(current, o)); current = Path.GetDirectoryName(current))
                {
                    try { if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any()) break; Directory.Delete(current); }
                    catch (IOException) { break; }
                    catch (UnauthorizedAccessException) { break; }
                }
            await restart();
        }
        catch (Exception installation)
        {
            try
            {
                var failures = new List<Exception>();
                foreach (string relative in deleted.AsEnumerable().Reverse())
                {
                    try
                    {
                        string current = Path.Combine(target, relative);
                        await RetryLockAsync(() => { Directory.CreateDirectory(Path.GetDirectoryName(current)!); File.Copy(Path.Combine(backup, relative), current, true); }, rollbackRetry, current);
                    }
                    catch (Exception ex) { failures.Add(ex); }
                }
                foreach (string relative in touched.AsEnumerable().Reverse())
                {
                    try
                    {
                        string destination = Path.Combine(target, relative);
                        if (originals.Contains(relative))
                            await RetryLockAsync(() => File.Copy(Path.Combine(backup, relative), destination, true), rollbackRetry, destination);
                        else if (File.Exists(destination))
                            await RetryLockAsync(() => { if (File.Exists(destination)) File.Delete(destination); }, rollbackRetry, destination);
                    }
                    catch (Exception ex) { failures.Add(ex); }
                }
                foreach (string dir in createdDirectories.AsEnumerable().Reverse())
                    try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch (Exception ex) { failures.Add(ex); }
                if (failures.Count > 0) throw new AggregateException(failures);
            }
            catch (Exception rollback) { throw new AggregateException("更新及恢复失败，旧文件保留在更新备份目录。", installation, rollback); }
            throw;
        }
    }

    public static void CleanStaleTemporaries(string directory)
    {
        if (!Directory.Exists(directory)) return;
        directory = Path.GetFullPath(directory);
        // Same scope rules as ValidateInstall: never walk a whole drive or a Git workspace.
        if (Path.GetPathRoot(directory) == Path.TrimEndingDirectorySeparator(directory) ||
            Directory.Exists(Path.Combine(directory, ".git")) || File.Exists(Path.Combine(directory, ".git")))
            return;
        void Sweep(string current)
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return; }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(current); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            foreach (string entry in entries)
            {
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0) Sweep(entry);
                    else if (TemporarySuffix.IsMatch(Path.GetFileName(entry))) TryDeleteQuietly(entry);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        Sweep(directory);
    }

    private static async Task ReplaceFileWithRetryAsync(string source, string destination, TimeSpan retryWindow)
    {
        string temporary = destination + ".update-" + Guid.NewGuid().ToString("N");
        try
        {
            await RetryLockAsync(() => File.Copy(source, temporary, true), retryWindow, source);
            await RetryLockAsync(() => File.Move(temporary, destination, true), retryWindow, destination);
        }
        finally
        {
            TryDeleteQuietly(temporary);
        }
    }

    private static async Task RetryLockAsync(Action operation, TimeSpan retryWindow, string? targetPath)
    {
        var deadline = DateTime.UtcNow + (retryWindow < TimeSpan.Zero ? TimeSpan.Zero : retryWindow);
        int delayMs = 80;
        while (true)
        {
            try
            {
                operation();
                return;
            }
            catch (Exception ex) when (IsTransientLock(ex, targetPath) && DateTime.UtcNow < deadline)
            {
                int remainingMs = (int)Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds);
                await Task.Delay(Math.Min(delayMs, remainingMs));
                delayMs = Math.Min(delayMs * 2, 500);
            }
        }
    }

    private static bool IsTransientLock(Exception ex, string? targetPath)
    {
        if (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException or DriveNotFoundException)
            return false;
        if (targetPath != null && File.Exists(targetPath))
        {
            try { if ((File.GetAttributes(targetPath) & FileAttributes.ReadOnly) != 0) return false; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (ex is UnauthorizedAccessException)
            return true;
        if (ex is IOException io)
            return (io.HResult & 0xFFFF) is 32 or 33 or 5;
        return false;
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

[JsonSerializable(typeof(UpdatePlan))]
public partial class UpdatePlanJsonContext : JsonSerializerContext;
