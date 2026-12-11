using System.Security.Cryptography;
using System.Text;
using Dfs.Client.Core;
using Dfs.Shared.Messages;

string server = Environment.GetEnvironmentVariable("METADATA_ENDPOINTS") ?? DfsClientOptions.DefaultEndpoint;
string user = Environment.GetEnvironmentVariable("ADMIN_USER") ?? "admin";
string? password = Environment.GetEnvironmentVariable("ADMIN_PASSWORD");
string? tlsCaPath = Environment.GetEnvironmentVariable("TLS_CA_CERT_PATH");
var cmdArgs = new List<string>();

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-s":
        case "--server":
            if (i + 1 < args.Length) server = args[++i];
            break;
        case "-u":
        case "--user":
            if (i + 1 < args.Length) user = args[++i];
            break;
        case "-p":
        case "--password":
            if (i + 1 < args.Length) password = args[++i];
            break;
        case "--ca":
            if (i + 1 < args.Length) tlsCaPath = args[++i];
            break;
        case "-h":
        case "--help":
            PrintHelp();
            return 0;
        default:
            cmdArgs.Add(args[i]);
            break;
    }
}

var options = new DfsClientOptions
{
    MetadataEndpoints = DfsClientOptions.ParseEndpoints(server),
    TlsCaCertificatePath = string.IsNullOrWhiteSpace(tlsCaPath) ? null : tlsCaPath,
    RequireTls = DfsClientOptions.FromEnvironment().RequireTls
};

await using var client = new DfsClient(options);

if (string.IsNullOrEmpty(password))
{
    Console.Write($"Password for {user}@{server}: ");
    password = ReadPassword();
}

try
{
    Console.WriteLine($"[CLI] Connecting to {server} as '{user}'...");
    var login = await client.LoginAsync(user, password);
    Console.WriteLine($"[CLI] Logged in as {login.User.Username} (id={login.User.Id}, roles=[{string.Join(", ", login.SystemRoles)}], expires={login.ExpiresAt:u})");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[CLI] Login failed: {ex.Message}");
    return 1;
}

if (cmdArgs.Count > 0)
{
    var ok = await ExecuteCommandAsync(client, cmdArgs.ToArray());
    try { await client.LogoutAsync(); } catch { }
    return ok ? 0 : 1;
}

Console.WriteLine("Type 'help' for commands, 'clear' to clear screen, or 'exit' to quit.");
while (true)
{
    Console.Write("dfs> ");
    var line = Console.ReadLine();
    if (line is null) break;
    var parts = SplitArgs(line);
    if (parts.Length == 0) continue;
    if (parts[0].Equals("exit", StringComparison.OrdinalIgnoreCase) ||
        parts[0].Equals("quit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    await ExecuteCommandAsync(client, parts);
}

try { await client.LogoutAsync(); } catch { }
Console.WriteLine("[CLI] Logged out.");
return 0;

static async Task<bool> ExecuteCommandAsync(DfsClient client, string[] parts)
{
    var cmd = parts[0].ToLowerInvariant();
    try
    {
        switch (cmd)
        {
            case "help":
                PrintHelp();
                return true;

            case "clear":
            case "cls":
                Console.Clear();
                return true;

            case "cluster":
            {
                var status = await client.ClusterStatusDetailsAsync();
                if (status.MetadataNodes is { Count: > 0 })
                {
                    Console.WriteLine($"Metadata Nodes ({status.MetadataNodes.Count}):");
                    foreach (var m in status.MetadataNodes)
                    {
                        Console.WriteLine($"  {m.NodeId,-8} {m.Address,-22} role={m.Role,-10} leader={m.IsLeader,-5} term={m.Term} health={m.Health}");
                    }
                }
                Console.WriteLine($"Data Servers ({status.DataServers.Count}):");
                foreach (var ds in status.DataServers)
                {
                    Console.WriteLine($"  {ds.NodeId,-8} {ds.Address,-22} status={ds.Status,-6} chunks={ds.ChunkCount,-4} free={ds.FreeBytes}/{ds.CapacityBytes} lastHb={ds.LastHeartbeat:HH:mm:ss}");
                }
                return true;
            }

            case "ls":
            {
                var path = NormalizePath(parts.Length > 1 ? parts[1] : "/");
                var items = await client.ListDirAsync(path);
                Console.WriteLine($"Listing {path} ({items.Count} item(s)):");
                foreach (var item in items)
                {
                    Console.WriteLine($"  [{item.Kind,-6}] v{item.CurrentVersion,-3} {item.Size,10} B  {item.Path}  (modified {item.ModifiedAt:u})");
                }
                return true;
            }

            case "stat":
            {
                RequireArgs(parts, 2, "stat <path>");
                var item = await client.StatAsync(NormalizePath(parts[1]));
                Console.WriteLine($"Id={item.Id} Path={item.Path} Kind={item.Kind} Size={item.Size} Version={item.CurrentVersion} Owner={item.OwnerId} Modified={item.ModifiedAt:u}");
                return true;
            }

            case "mkdir":
            {
                RequireArgs(parts, 2, "mkdir <path>");
                var item = await client.CreateFolderAsync(NormalizePath(parts[1]));
                Console.WriteLine($"Created folder: {item.Path} (id={item.Id})");
                return true;
            }

            case "upload":
            {
                RequireArgs(parts, 3, "upload <localPath> <remotePath> [baseVersion]");
                var localPath = parts[1];
                var remotePath = NormalizePath(parts[2]);
                if (!File.Exists(localPath))
                {
                    Console.Error.WriteLine($"[ERROR] Local file not found: '{localPath}'");
                    return false;
                }
                int baseVersion = 0;
                if (parts.Length > 3 && !int.TryParse(parts[3], out baseVersion))
                {
                    Console.Error.WriteLine($"[ERROR] Invalid baseVersion '{parts[3]}' (expected integer, e.g. 0 for new file or 1 for v2).");
                    return false;
                }
                await using var fs = File.OpenRead(localPath);
                var res = await client.UploadFileAsync(remotePath, fs, baseVersion);
                Console.WriteLine($"Uploaded {localPath} -> {res.Item.Path} (v{res.Version}, {res.Item.Size} bytes)");
                return true;
            }

            case "download":
            {
                RequireArgs(parts, 3, "download <remotePath> <localPath> [version]");
                var remotePath = NormalizePath(parts[1]);
                var localPath = parts[2];
                int version = 0;
                if (parts.Length > 3 && !int.TryParse(parts[3], out version))
                {
                    Console.Error.WriteLine($"[ERROR] Invalid version '{parts[3]}' (expected integer, 0 = latest).");
                    return false;
                }
                var parentDir = Path.GetDirectoryName(Path.GetFullPath(localPath));
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }
                await using (var fs = File.Create(localPath))
                {
                    await client.DownloadFileAsync(remotePath, fs, version);
                }
                var bytes = await File.ReadAllBytesAsync(localPath);
                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                Console.WriteLine($"Downloaded {remotePath} -> {localPath} ({bytes.Length} bytes, sha256={hash})");
                return true;
            }

            case "versions":
            {
                RequireArgs(parts, 2, "versions <path>");
                var versions = await client.ListVersionsAsync(NormalizePath(parts[1]));
                foreach (var v in versions)
                {
                    Console.WriteLine($"  v{v.Version,-3} size={v.Size,10} B  chunks={v.ChunkCount}  by={v.CreatedBy}  at={v.CreatedAt:u}");
                }
                return true;
            }

            case "rename":
            {
                RequireArgs(parts, 3, "rename <path> <newName>");
                var item = await client.RenameAsync(NormalizePath(parts[1]), parts[2]);
                Console.WriteLine($"Renamed -> {item.Path}");
                return true;
            }

            case "mv":
            {
                RequireArgs(parts, 3, "mv <path> <newParentPath>");
                var item = await client.MoveAsync(NormalizePath(parts[1]), NormalizePath(parts[2]));
                Console.WriteLine($"Moved -> {item.Path}");
                return true;
            }

            case "rm":
            {
                RequireArgs(parts, 2, "rm <path>");
                var path = NormalizePath(parts[1]);
                await client.DeleteItemAsync(path);
                Console.WriteLine($"Deleted: {path}");
                return true;
            }

            case "roles":
            {
                var roles = await client.ListRolesAsync();
                Console.WriteLine($"Roles ({roles.Count}):");
                foreach (var r in roles)
                {
                    Console.WriteLine($"  {r.Id,-18} {r.Name,-14} scope={r.Scope,-6} builtIn={r.BuiltIn,-5} perms=[{string.Join(", ", r.Permissions)}]");
                }
                return true;
            }

            case "create-role":
            {
                RequireArgs(parts, 4, "create-role <name> <System|Item> <perm1,perm2,...>");
                if (!Enum.TryParse<RoleScope>(parts[2], ignoreCase: true, out var scope))
                {
                    Console.Error.WriteLine($"[ERROR] Invalid scope '{parts[2]}'. Use 'System' or 'Item'.");
                    return false;
                }
                var perms = parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var role = await client.CreateRoleAsync(parts[1], scope, perms);
                Console.WriteLine($"Created role: {role.Id} ({role.Name}, scope={role.Scope}, perms=[{string.Join(", ", role.Permissions)}])");
                return true;
            }

            case "update-role":
            {
                RequireArgs(parts, 3, "update-role <roleId> <perm1,perm2,...>");
                var perms = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var role = await client.UpdateRoleAsync(parts[1], perms);
                Console.WriteLine($"Updated role: {role.Id} ({role.Name}, perms=[{string.Join(", ", role.Permissions)}])");
                return true;
            }

            case "audit":
            {
                int limit = 20;
                if (parts.Length > 1 && (!int.TryParse(parts[1], out limit) || limit < 1 || limit > 1000))
                {
                    Console.Error.WriteLine($"[ERROR] Invalid limit '{parts[1]}' (expected integer between 1 and 1000).");
                    return false;
                }
                var entries = await client.ListAuditAsync(limit: limit);
                Console.WriteLine($"Audit entries ({entries.Count}):");
                foreach (var a in entries)
                {
                    Console.WriteLine($"  #{a.Seq,-5} {a.Time:HH:mm:ss} user={a.UserId} action={a.Action,-14} target={a.Target} allowed={a.Allowed}");
                }
                return true;
            }

            default:
                Console.WriteLine($"Unknown command '{cmd}'. Type 'help' for usage.");
                return false;
        }
    }
    catch (DfsException ex)
    {
        Console.Error.WriteLine($"[DFS ERROR] {ex.Code}: {ex.Message}");
        return false;
    }
    catch (NotSupportedException ex)
    {
        Console.Error.WriteLine($"[NOT IMPLEMENTED] {ex.Message}");
        return false;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[ERROR] {ex.GetType().Name}: {ex.Message}");
        return false;
    }
}

static string NormalizePath(string path)
{
    if (string.IsNullOrWhiteSpace(path)) return "/";
    return path.StartsWith('/') ? path : "/" + path;
}

static void RequireArgs(string[] parts, int minCount, string usage)
{
    if (parts.Length < minCount)
        throw new ArgumentException($"Usage: {usage}");
}

static string[] SplitArgs(string line)
{
    var result = new List<string>();
    var current = new StringBuilder();
    bool inQuotes = false;
    foreach (var ch in line)
    {
        if (ch == '"') { inQuotes = !inQuotes; continue; }
        if (char.IsWhiteSpace(ch) && !inQuotes)
        {
            if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
        }
        else
        {
            current.Append(ch);
        }
    }
    if (current.Length > 0) result.Add(current.ToString());
    return result.ToArray();
}

static string ReadPassword()
{
    var sb = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); break; }
        if (key.Key == ConsoleKey.Backspace && sb.Length > 0) { sb.Length--; continue; }
        if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
    }
    return sb.ToString();
}

static void PrintHelp()
{
    Console.WriteLine("""
    DFS CLI Client (Production)
    Usage:
      dotnet run --project src/Dfs.Client.Cli -- [-s host:port] [-u user] [-p pass] [--ca certPath] [command args...]

    Commands:
      cluster                              Show Metadata & Data Server cluster status
      ls [path]                            List directory (default: /)
      stat <path>                          Show file/folder metadata
      mkdir <path>                         Create folder
      upload <local> <remote> [baseVer]    Upload local file (baseVer: 0 for new, N for vN+1)
      download <remote> <local> [ver]      Download file and print SHA-256 (ver: 0 = latest)
      versions <path>                      List file versions
      rename <path> <newName>              Rename item
      mv <path> <newParentPath>            Move item
      rm <path>                            Delete item
      roles                                List RBAC roles & permissions
      create-role <name> <Scope> <perms>   Create custom role (Scope: System|Item, comma-separated perms)
      update-role <roleId> <perms>         Update role permissions (comma-separated)
      audit [limit]                        List recent audit logs (1-1000, default: 20)
      clear                                Clear the console screen
      exit                                 Quit interactive mode
    """);
}
