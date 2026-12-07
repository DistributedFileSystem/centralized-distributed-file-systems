using System.Security.Cryptography;
using System.Text;
using Dfs.Client.Core;
using Dfs.Shared.Messages;

string server = Environment.GetEnvironmentVariable("METADATA_ENDPOINTS") ?? "127.0.0.1:7000";
string user = Environment.GetEnvironmentVariable("ADMIN_USER") ?? "admin";
string? password = Environment.GetEnvironmentVariable("ADMIN_PASSWORD");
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
        case "-h":
        case "--help":
            PrintHelp();
            return 0;
        default:
            cmdArgs.Add(args[i]);
            break;
    }
}

if (string.IsNullOrEmpty(password))
{
    Console.Write($"Password for {user}@{server}: ");
    password = ReadPassword();
}

await using var client = new DfsClient(server);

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

Console.WriteLine("Type 'help' for commands, 'smoke' for end-to-end backend test, or 'exit' to quit.");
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
                    Console.WriteLine("Metadata Nodes:");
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
                if (parts.Length > 3 && !int.TryParse(parts[3], out var baseVersion))
                {
                    Console.Error.WriteLine($"[ERROR] Invalid baseVersion '{parts[3]}' (expected integer, e.g. 0 for new file or 1 for v2).");
                    return false;
                }
                var ver = parts.Length > 3 ? int.Parse(parts[3]) : 0;
                await using var fs = File.OpenRead(localPath);
                var res = await client.UploadFileAsync(remotePath, fs, ver);
                Console.WriteLine($"Uploaded {localPath} -> {res.Item.Path} (v{res.Version}, {res.Item.Size} bytes)");
                return true;
            }

            case "download":
            {
                RequireArgs(parts, 3, "download <remotePath> <localPath> [version]");
                var remotePath = NormalizePath(parts[1]);
                var localPath = parts[2];
                if (parts.Length > 3 && !int.TryParse(parts[3], out _))
                {
                    Console.Error.WriteLine($"[ERROR] Invalid version '{parts[3]}' (expected integer, 0 = latest).");
                    return false;
                }
                var version = parts.Length > 3 ? int.Parse(parts[3]) : 0;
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
                var scope = Enum.Parse<RoleScope>(parts[2], ignoreCase: true);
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

            case "users":
            {
                var users = await client.ListUsersAsync();
                foreach (var u in users)
                {
                    Console.WriteLine($"  {u.Id}  {u.Username,-16} disabled={u.Disabled}");
                }
                return true;
            }

            case "audit":
            {
                var limit = parts.Length > 1 ? int.Parse(parts[1]) : 20;
                var entries = await client.ListAuditAsync(limit: limit);
                foreach (var a in entries)
                {
                    Console.WriteLine($"  #{a.Seq,-5} {a.Time:HH:mm:ss} user={a.UserId} action={a.Action,-14} target={a.Target} allowed={a.Allowed}");
                }
                return true;
            }

            case "smoke":
                return await RunSmokeTestAsync(client);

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

static async Task<bool> RunSmokeTestAsync(DfsClient client)
{
    var tag = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
    var folder = $"/cli-smoke-{tag}";
    var file = $"{folder}/hello.txt";
    var payload = Encoding.UTF8.GetBytes($"DFS CLI smoke test at {DateTime.UtcNow:O}\n" + new string('A', 4096));
    var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

    Console.WriteLine("=== [1/6] Cluster Status ===");
    var status = await client.ClusterStatusDetailsAsync();
    var alive = status.DataServers.Count(d => d.Status == DataServerStatus.Alive);
    Console.WriteLine($"Data servers: {status.DataServers.Count} total, {alive} Alive");
    foreach (var ds in status.DataServers)
        Console.WriteLine($"  - {ds.NodeId} ({ds.Address}): {ds.Status}, chunks={ds.ChunkCount}");
    if (alive == 0)
    {
        Console.Error.WriteLine("FAIL: No Alive data servers available for upload.");
        return false;
    }

    Console.WriteLine($"=== [2/6] Create Folder {folder} ===");
    await client.CreateFolderAsync(folder);

    Console.WriteLine($"=== [3/6] Upload {file} ({payload.Length} bytes) ===");
    using (var upStream = new MemoryStream(payload))
    {
        var committed = await client.UploadFileAsync(file, upStream, baseVersion: 0);
        Console.WriteLine($"Committed v{committed.Version}, size={committed.Item.Size}");
    }

    Console.WriteLine($"=== [4/6] List & Versions ===");
    var items = await client.ListDirAsync(folder);
    var versions = await client.ListVersionsAsync(file);
    Console.WriteLine($"Dir entries: {items.Count}, Versions: {versions.Count}");

    Console.WriteLine($"=== [5/6] Download & Verify SHA-256 ===");
    using (var downStream = new MemoryStream())
    {
        await client.DownloadFileAsync(file, downStream);
        var actualHash = Convert.ToHexString(SHA256.HashData(downStream.ToArray())).ToLowerInvariant();
        if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"FAIL: SHA-256 mismatch! expected={expectedHash}, actual={actualHash}");
            return false;
        }
        Console.WriteLine($"SHA-256 verified: {actualHash}");
    }

    Console.WriteLine($"=== [6/6] Cleanup {folder} ===");
    await client.DeleteItemAsync(file);
    await client.DeleteItemAsync(folder);
    Console.WriteLine("PASS: Full backend smoke test succeeded!");
    return true;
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
    DFS Backend Test CLI (no GUI required)
    Usage:
      dotnet run --project src/Dfs.Client.Cli -- [-s host:port] [-u user] [-p pass] [command args...]

    Commands:
      smoke                                Run full E2E flow (cluster -> mkdir -> upload -> ls -> download -> verify -> rm)
      cluster                              Show Metadata & Data Server cluster status
      ls [path]                            List directory (default: /)
      stat <path>                          Show file/folder metadata
      mkdir <path>                         Create folder
      upload <local> <remote> [baseVer]    Upload local file
      download <remote> <local> [ver]      Download file and print SHA-256
      versions <path>                      List file versions
      rename <path> <newName>              Rename item
      mv <path> <newParentPath>            Move item
      rm <path>                            Delete item
      roles                                List RBAC roles & permissions
      create-role <name> <Scope> <perms>   Create custom role (Scope: System|Item, comma-separated perms)
      update-role <roleId> <perms>         Update role permissions (comma-separated)
      audit [limit]                        List recent audit logs (default: 20)
      users                                List users (pending M2-13)
      clear                                Clear the console screen
      exit                                 Quit interactive mode
    """);
}
