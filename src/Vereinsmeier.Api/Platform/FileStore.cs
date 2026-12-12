namespace Vereinsmeier.Api.Platform;

public interface IFileStore
{
    Task SaveAsync(string key, Stream content, CancellationToken ct = default);
    Task<Stream?> OpenAsync(string key, CancellationToken ct = default);
    Task MoveAsync(string fromKey, string toKey, CancellationToken ct = default);
    /// <summary>Deletes the file if it exists.</summary>
    Task DeleteAsync(string key, CancellationToken ct = default);
}

/// <summary>Stores files below a root directory (a persistent volume in the cluster). Keys are relative paths.</summary>
public sealed class LocalFileStore(string root) : IFileStore
{
    private string PathFor(string key)
    {
        var full = Path.GetFullPath(Path.Combine(root, key));
        if (!full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Invalid storage key.", nameof(key));
        return full;
    }

    public async Task SaveAsync(string key, Stream content, CancellationToken ct = default)
    {
        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        try
        {
            await content.CopyToAsync(f, ct);
            await f.FlushAsync(ct);
        }
        catch
        {
            // A full disk or a cancelled request must not leave half a file under this name.
            File.Delete(path);
            throw;
        }
    }

    public Task<Stream?> OpenAsync(string key, CancellationToken ct = default)
    {
        var path = PathFor(key);
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    public Task MoveAsync(string fromKey, string toKey, CancellationToken ct = default)
    {
        var to = PathFor(toKey);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(PathFor(fromKey), to);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var path = PathFor(key);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }
}
