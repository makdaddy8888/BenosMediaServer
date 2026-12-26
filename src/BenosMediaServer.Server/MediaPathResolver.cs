namespace BenosMediaServer.Server;

public static class MediaPathResolver
{
    public static string? ResolveExistingFile(LibraryRecord library, MediaItemRecord item)
    {
        if (string.IsNullOrWhiteSpace(library.Path) || string.IsNullOrWhiteSpace(item.RelativePath))
        {
            return null;
        }

        var root = Path.GetFullPath(library.Path);
        var combined = Path.GetFullPath(Path.Combine(root, item.RelativePath));
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(combined, root, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return File.Exists(combined) ? combined : null;
    }
}
