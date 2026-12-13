using System.Collections;
using System.Reflection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace BluettiAC70P.Storage;

/// <summary>
/// Serves embedded <c>wwwroot/*</c> assets directly from the compiled assembly so single-file
/// executables work cleanly from any working directory without requiring an external <c>wwwroot</c> folder.
/// </summary>
internal sealed class EmbeddedWwwrootFileProvider : IFileProvider
{
    private const string Prefix = "wwwroot/";
    private readonly Assembly _assembly;
    private readonly DateTimeOffset _stamp = DateTimeOffset.UtcNow;
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

    public EmbeddedWwwrootFileProvider(Assembly assembly)
    {
        _assembly = assembly;
        foreach (var rawName in assembly.GetManifestResourceNames())
        {
            var norm = rawName.Replace('\\', '/');
            if (!norm.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var relPath = "/" + norm[Prefix.Length..].TrimStart('/');
            _files[relPath] = rawName;
        }
    }

    public int AssetCount => _files.Count;

    public IFileInfo GetFileInfo(string subpath)
    {
        if (string.IsNullOrEmpty(subpath))
            return new NotFoundFileInfo(subpath);

        var key = "/" + subpath.Replace('\\', '/').TrimStart('/');
        if (_files.TryGetValue(key, out var resourceName))
            return new EmbeddedResourceFileInfo(_assembly, resourceName, Path.GetFileName(key), _stamp);

        return new NotFoundFileInfo(subpath);
    }

    public IDirectoryContents GetDirectoryContents(string subpath)
    {
        var dirPrefix = "/" + (subpath ?? string.Empty).Replace('\\', '/').Trim('/');
        if (dirPrefix != "/") dirPrefix += "/";

        var entries = _files
            .Where(kv => kv.Key.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
            .Where(kv => kv.Key.IndexOf('/', dirPrefix.Length) < 0)
            .Select(kv => (IFileInfo)new EmbeddedResourceFileInfo(_assembly, kv.Value, Path.GetFileName(kv.Key), _stamp))
            .ToList();

        return entries.Count > 0
            ? new SimpleDirectoryContents(entries)
            : NotFoundDirectoryContents.Singleton;
    }

    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

    private sealed class EmbeddedResourceFileInfo(
        Assembly assembly,
        string resourceName,
        string name,
        DateTimeOffset lastModified) : IFileInfo
    {
        private long? _length;

        public bool Exists => true;
        public string Name => name;
        public string? PhysicalPath => null;
        public DateTimeOffset LastModified => lastModified;
        public bool IsDirectory => false;

        public long Length
        {
            get
            {
                if (_length.HasValue) return _length.Value;
                using var s = assembly.GetManifestResourceStream(resourceName);
                _length = s?.Length ?? 0;
                return _length.Value;
            }
        }

        public Stream CreateReadStream() =>
            assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Embedded asset not found: {resourceName}");
    }

    private sealed class SimpleDirectoryContents(List<IFileInfo> entries) : IDirectoryContents
    {
        public bool Exists => true;
        public IEnumerator<IFileInfo> GetEnumerator() => entries.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => entries.GetEnumerator();
    }
}
