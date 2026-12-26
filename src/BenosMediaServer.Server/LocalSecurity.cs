using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BenosMediaServer.Server;

public static class LocalSecurity
{
    public const string MediaFormats =
        "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,mpegts,mpeg,mpegvideo,asf,flv,ogg,dv,h264,hevc,m4v,vc1,mjpeg,nut,rm,mxf," +
        "jpeg_pipe,png_pipe,webp_pipe,image2";

    public static bool IsLoopbackHost(string host)
    {
        host = host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
    }

    public static void UseLocalSecurity(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var headers = context.Response.Headers;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                "img-src 'self' data: blob:; media-src 'self' blob:; connect-src 'self'; " +
                "object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";

            if (request.Path.StartsWithSegments("/api"))
                headers.CacheControl = "no-store";

            var remote = context.Connection.RemoteIpAddress;
            if (remote is { IsIPv4MappedToIPv6: true })
                remote = remote.MapToIPv4();

            if (!IsLoopbackHost(request.Host.Host) || (remote is not null && !IPAddress.IsLoopback(remote)))
            {
                await Reject(context, "This server accepts only local requests.");
                return;
            }

            var safe = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
            var origin = request.Headers.Origin.ToString();
            var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
            var foreignOrigin = false;
            if (request.Headers.ContainsKey("Origin"))
            {
                foreignOrigin = !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                    !uri.Scheme.Equals(request.Scheme, StringComparison.OrdinalIgnoreCase) ||
                    !uri.Authority.Equals(NormalizeHost(request), StringComparison.OrdinalIgnoreCase);
            }

            var foreignSite = fetchSite.Length > 0 &&
                !fetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase) &&
                !fetchSite.Equals("none", StringComparison.OrdinalIgnoreCase);
            var pageNavigation = safe && !request.Path.StartsWithSegments("/api") &&
                request.Headers["Sec-Fetch-Mode"].ToString() == "navigate" &&
                request.Headers["Sec-Fetch-Dest"].ToString() == "document";

            if (!pageNavigation && (foreignOrigin || foreignSite))
            {
                await Reject(context, "Requests from other websites are blocked.");
                return;
            }

            await next();
        });
    }

    private static string NormalizeHost(HttpRequest request)
    {
        var host = request.Host;
        if ((request.Scheme == "http" && host.Port == 80) || (request.Scheme == "https" && host.Port == 443))
            return host.Host;
        return host.Value ?? "";
    }

    private static Task Reject(HttpContext context, string message)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return context.Response.WriteAsJsonAsync(new { error = message });
    }

    public static void SecureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsWindows())
            SecureWindowsDirectory(path);
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [SupportedOSPlatform("windows")]
    private static void SecureWindowsDirectory(string path)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(path));
        if (directory.Parent is null)
            throw new InvalidOperationException("A drive root cannot be used as a private application folder.");
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"The private application folder cannot be a link: {directory.FullName}");

        var user = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Could not determine the current Windows user.");
        var allowed = new[]
        {
            user,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };

        var current = directory.GetAccessControl(AccessControlSections.Access);
        var rules = current.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        if (current.AreAccessRulesProtected &&
            rules.All(r => r.AccessControlType == AccessControlType.Allow &&
                           allowed.Any(a => a.Equals(r.IdentityReference))) &&
            allowed.All(a => rules.Any(r => a.Equals(r.IdentityReference) &&
                                            (r.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl &&
                                            r.InheritanceFlags == inheritance)))
            return;

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in allowed.Distinct())
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
        }
        directory.SetAccessControl(security);
    }
}
