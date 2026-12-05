using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Dfs.Client.Core;
using Dfs.Shared.Messages;

namespace Dfs.AcceptanceTests;

/// <summary>
/// Manages an isolated DFS cluster (1 Metadata Server + 2 Data Servers) that supports
/// stopping and restarting the Metadata Server against the same DATA_DIR and LISTEN_PORT.
/// Intended for persistence and recovery acceptance tests (T-01, T-02).
/// </summary>
public sealed class RestartableClusterFixture : IAsyncLifetime
{
    private readonly int _snapshotIntervalOps;
    private Process? _metaProcess;
    private Process? _dataProcess1;
    private Process? _dataProcess2;

    private string? _metaDir;
    private string? _dataDir1;
    private string? _dataDir2;
    private string? _metaDll;

    private readonly List<string> _logs = new();

    public RestartableClusterFixture(int snapshotIntervalOps = 5)
    {
        _snapshotIntervalOps = snapshotIntervalOps;
    }

    public string Host { get; } = "127.0.0.1";
    public int MetadataPort { get; private set; }
    public int DataPort1 { get; private set; }
    public int DataPort2 { get; private set; }

    public string AdminUser { get; } = "admin";
    public string AdminPassword { get; } = "replace-with-local-dev-admin-password";
    public string TokenKey { get; } = "acceptance-tests-hmac-token-secret-32b!";

    public string MetadataEndpoint => $"{Host}:{MetadataPort}";

    public string MetadataDataDir =>
        _metaDir ?? throw new InvalidOperationException("Fixture has not been initialized.");

    public string MetadataDatabasePath => Path.Combine(MetadataDataDir, "metadata.db");
    public string OpLogPath => Path.Combine(MetadataDataDir, "oplog.jsonl");
    public string SnapshotDir => Path.Combine(MetadataDataDir, "snapshots");
    public string SnapshotDbPath => Path.Combine(SnapshotDir, "snapshot.db");
    public string SnapshotMetaPath => Path.Combine(SnapshotDir, "snapshot.meta.json");

    public async Task InitializeAsync()
    {
        _metaDll = ResolveDll("Dfs.MetadataServer");
        var dataDll = ResolveDll("Dfs.DataServer");

        var runId = Guid.NewGuid().ToString("N");
        _metaDir = Path.Combine(Path.GetTempPath(), $"dfs-restart-meta-{runId}");
        _dataDir1 = Path.Combine(Path.GetTempPath(), $"dfs-restart-ds1-{runId}");
        _dataDir2 = Path.Combine(Path.GetTempPath(), $"dfs-restart-ds2-{runId}");

        Directory.CreateDirectory(_metaDir);
        Directory.CreateDirectory(_dataDir1);
        Directory.CreateDirectory(_dataDir2);

        // Start Metadata Server on an ephemeral port first, then reuse that exact port on restarts
        // so the running Data Servers can automatically reconnect and re-register.
        await StartMetadataServerCoreAsync(listenPort: 0).ConfigureAwait(false);

        var (p1, p2) = GetTwoFreePorts();
        DataPort1 = p1;
        DataPort2 = p2;

        _dataProcess1 = StartDataServerProcess(dataDll, "ds-restart-1", DataPort1, _dataDir1);
        _dataProcess2 = StartDataServerProcess(dataDll, "ds-restart-2", DataPort2, _dataDir2);

        await WaitForClusterAliveAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the Metadata Server process while preserving <see cref="MetadataDataDir"/>.
    /// </summary>
    public async Task StopMetadataServerAsync()
    {
        if (_metaProcess is null)
        {
            return;
        }

        try
        {
            if (!_metaProcess.HasExited)
            {
                _metaProcess.Kill(entireProcessTree: true);
                await _metaProcess.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Process may have already exited
        }
        finally
        {
            _metaProcess.Dispose();
            _metaProcess = null;
        }
    }

    /// <summary>
    /// Starts the Metadata Server process on the same <see cref="MetadataPort"/> and <see cref="MetadataDataDir"/>,
    /// then waits until both Data Servers re-register as Alive.
    /// </summary>
    public async Task StartMetadataServerAsync()
    {
        if (_metaProcess is not null && !_metaProcess.HasExited)
        {
            throw new InvalidOperationException("Metadata Server is already running.");
        }

        await StartMetadataServerCoreAsync(listenPort: MetadataPort).ConfigureAwait(false);
        await WaitForClusterAliveAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops and restarts the Metadata Server on the same <see cref="MetadataPort"/> and <see cref="MetadataDataDir"/>.
    /// </summary>
    public async Task RestartMetadataServerAsync()
    {
        await StopMetadataServerAsync().ConfigureAwait(false);
        await StartMetadataServerAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the SQLite database file and its WAL/SHM/journal sidecars inside the isolated test directory.
    /// Must only be called while the Metadata Server is stopped.
    /// </summary>
    public void DeleteMetadataDatabaseFiles()
    {
        if (_metaProcess is not null && !_metaProcess.HasExited)
        {
            throw new InvalidOperationException("Stop the Metadata Server before deleting its SQLite files.");
        }

        var dbPath = MetadataDatabasePath;
        foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    public async Task<DfsClient> CreateAdminClientAsync(CancellationToken cancellationToken = default)
    {
        var options = new DfsClientOptions
        {
            MetadataEndpoints = [MetadataEndpoint],
            RequestTimeout = TimeSpan.FromSeconds(15)
        };

        var client = new DfsClient(options);
        await client.LoginAsync(AdminUser, AdminPassword, cancellationToken).ConfigureAwait(false);
        return client;
    }

    private async Task StartMetadataServerCoreAsync(int listenPort)
    {
        var metaDll = _metaDll ?? throw new InvalidOperationException("Metadata Server DLL path not resolved.");
        var metaDir = MetadataDataDir;

        var metaPsi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(metaDll) ?? AppContext.BaseDirectory
        };
        metaPsi.ArgumentList.Add(metaDll);

        metaPsi.EnvironmentVariables["NODE_ROLE"] = "metadata";
        metaPsi.EnvironmentVariables["NODE_ID"] = "meta-restart";
        metaPsi.EnvironmentVariables["LISTEN_PORT"] = listenPort.ToString();
        metaPsi.EnvironmentVariables["ADVERTISE_HOST"] = Host;
        metaPsi.EnvironmentVariables["DATA_DIR"] = metaDir;
        metaPsi.EnvironmentVariables["ADMIN_USER"] = AdminUser;
        metaPsi.EnvironmentVariables["ADMIN_PASSWORD"] = AdminPassword;
        metaPsi.EnvironmentVariables["TOKEN_KEY"] = TokenKey;
        metaPsi.EnvironmentVariables["SNAPSHOT_INTERVAL_OPS"] = _snapshotIntervalOps.ToString();

        _metaProcess = new Process { StartInfo = metaPsi };

        var metaPortTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metaPortRegex = new Regex(@"is listening on port (\d+)", RegexOptions.Compiled);

        _metaProcess.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_logs) _logs.Add($"[META OUT] {e.Data}");
            var m = metaPortRegex.Match(e.Data);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var port))
            {
                metaPortTcs.TrySetResult(port);
            }
        };
        _metaProcess.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_logs) _logs.Add($"[META ERR] {e.Data}");
        };

        _metaProcess.Start();
        _metaProcess.BeginOutputReadLine();
        _metaProcess.BeginErrorReadLine();

        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            cts.Token.Register(() => metaPortTcs.TrySetCanceled());
            MetadataPort = await metaPortTcs.Task.ConfigureAwait(false);
        }

        await WaitForSocketAsync(Host, MetadataPort, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    private Process StartDataServerProcess(string dataDll, string nodeId, int listenPort, string dataDir)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(dataDll) ?? AppContext.BaseDirectory
        };
        psi.ArgumentList.Add(dataDll);

        psi.EnvironmentVariables["NODE_ROLE"] = "data";
        psi.EnvironmentVariables["NODE_ID"] = nodeId;
        psi.EnvironmentVariables["LISTEN_PORT"] = listenPort.ToString();
        psi.EnvironmentVariables["ADVERTISE_HOST"] = Host;
        psi.EnvironmentVariables["METADATA_ENDPOINTS"] = $"{Host}:{MetadataPort}";
        psi.EnvironmentVariables["DATA_DIR"] = dataDir;
        psi.EnvironmentVariables["TOKEN_KEY"] = TokenKey;
        psi.EnvironmentVariables["CAPACITY_BYTES"] = (50L * 1024 * 1024 * 1024).ToString();

        var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_logs) _logs.Add($"[{nodeId} OUT] {e.Data}");
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_logs) _logs.Add($"[{nodeId} ERR] {e.Data}");
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return proc;
    }

    private async Task WaitForClusterAliveAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await using var client = await RawTcpTestClient.ConnectAsync(Host, MetadataPort).ConfigureAwait(false);
                var helloRes = await client.HandshakeAsync().ConfigureAwait(false);
                if (helloRes.ProtocolVersion == 1)
                {
                    var loginReq = new Login(Guid.NewGuid().ToString("D"), AdminUser, AdminPassword);
                    await client.SendMessageAsync(MessageType.Login, loginReq).ConfigureAwait(false);

                    var loginRes = await client.ReceiveMessageAsync<LoginResponse>(MessageType.LoginResponse).ConfigureAwait(false);
                    if (loginRes is not null && !string.IsNullOrWhiteSpace(loginRes.Session))
                    {
                        var statusReq = new ClusterStatus(Guid.NewGuid().ToString("D"), loginRes.Session);
                        await client.SendMessageAsync(MessageType.ClusterStatus, statusReq).ConfigureAwait(false);

                        var statusRes = await client.ReceiveMessageAsync<ClusterStatusResponse>(MessageType.ClusterStatusResponse).ConfigureAwait(false);
                        if (statusRes is not null)
                        {
                            var aliveCount = statusRes.DataServers.Count(s => s.Status == DataServerStatus.Alive);
                            if (aliveCount >= 2)
                            {
                                return;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_logs) _logs.Add($"[PROBE ERR] {ex.Message}");
            }

            await Task.Delay(200).ConfigureAwait(false);
        }

        string logDump;
        lock (_logs) logDump = string.Join(Environment.NewLine, _logs);

        throw new InvalidOperationException(
            $"Restartable cluster failed to initialize/recover: Data servers failed to register as Alive within {timeout.TotalSeconds}s.{Environment.NewLine}Logs:{Environment.NewLine}{logDump}");
    }

    private static async Task WaitForSocketAsync(string host, int port, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
                if (tcp.Connected) return;
            }
            catch
            {
                // Continue waiting
            }
            await Task.Delay(100).ConfigureAwait(false);
        }

        throw new TimeoutException($"Could not connect to {host}:{port} within {timeout.TotalSeconds} seconds.");
    }

    public async Task DisposeAsync()
    {
        void KillProcess(ref Process? proc)
        {
            if (proc is null) return;
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
            catch
            {
            }
            finally
            {
                proc.Dispose();
                proc = null;
            }
        }

        KillProcess(ref _dataProcess1);
        KillProcess(ref _dataProcess2);
        KillProcess(ref _metaProcess);

        void DeleteDir(string? dir)
        {
            if (dir is null || !Directory.Exists(dir)) return;
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }

        DeleteDir(_dataDir1);
        DeleteDir(_dataDir2);
        DeleteDir(_metaDir);

        await Task.CompletedTask;
    }

    private static (int Port1, int Port2) GetTwoFreePorts()
    {
        using var l1 = new TcpListener(IPAddress.Loopback, 0);
        l1.Start();
        var p1 = ((IPEndPoint)l1.LocalEndpoint).Port;

        using var l2 = new TcpListener(IPAddress.Loopback, 0);
        l2.Start();
        var p2 = ((IPEndPoint)l2.LocalEndpoint).Port;

        l1.Stop();
        l2.Stop();
        return (p1, p2);
    }

    private static string? TryFindSolutionDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Dfs.sln")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }

        return null;
    }

    private static string ResolveDll(string projectName)
    {
        var candidates = new List<string>();
        var baseDirDll = Path.Combine(AppContext.BaseDirectory, $"{projectName}.dll");
        candidates.Add(baseDirDll);
        if (File.Exists(baseDirDll))
        {
            return Path.GetFullPath(baseDirDll);
        }

        var slnDir = TryFindSolutionDirectory();
        if (slnDir is not null)
        {
            var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
            var tfm = !string.IsNullOrWhiteSpace(baseDir.Name) ? baseDir.Name : "net10.0";
            var config = baseDir.Parent?.Name;

            if (string.Equals(config, "Release", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Release", tfm, $"{projectName}.dll"));
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Release", "net10.0", $"{projectName}.dll"));
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Debug", tfm, $"{projectName}.dll"));
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Debug", "net10.0", $"{projectName}.dll"));
            }
            else if (string.Equals(config, "Debug", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Debug", tfm, $"{projectName}.dll"));
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Debug", "net10.0", $"{projectName}.dll"));
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Release", tfm, $"{projectName}.dll"));
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Release", "net10.0", $"{projectName}.dll"));
            }
            else
            {
                if (!string.IsNullOrEmpty(config))
                {
                    candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", config, tfm, $"{projectName}.dll"));
                }
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Release", "net10.0", $"{projectName}.dll"));
                candidates.Add(Path.Combine(slnDir, "src", projectName, "bin", "Debug", "net10.0", $"{projectName}.dll"));
            }

            foreach (var candidate in candidates.Distinct())
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        throw new FileNotFoundException(
            $"{projectName}.dll was not found at any candidate path: [{string.Join(", ", candidates.Distinct())}]. Ensure solution or project is built first.");
    }
}
