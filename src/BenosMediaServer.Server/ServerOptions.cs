namespace BenosMediaServer.Server;

public sealed class ServerOptions
{
    public const string SectionName = "Server";

    public string BindAddress { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8741;
    public string DataDirectory { get; set; } = "data";
    public string FfprobePath { get; set; } = "ffprobe";
    public string? TmdbApiKey { get; set; }
    public List<LibraryOptions> Libraries { get; set; } = [];
}

public sealed class LibraryOptions
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "movies";
    public string Path { get; set; } = "";
}
