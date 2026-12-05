using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dfs.Shared.Messages;

namespace Dfs.AcceptanceTests;

/// <summary>
/// Black-box acceptance tests for Issue #41 covering T-01 (Metadata Server restart persistence)
/// and T-02 (SQLite recovery from snapshot + op log).
/// Note: T-08 (two independent users concurrent save conflict) is currently blocked for automated
/// testing because MetadataServerHost does not yet dispatch TCP CreateUser / CreateGrant messages.
/// </summary>
public sealed class PersistenceAcceptanceTests
{
    private static string ComputeSha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static byte[] MakePayload(string label, int extraBytes = 256)
    {
        var prefix = Encoding.UTF8.GetBytes(label + "|");
        var data = new byte[prefix.Length + extraBytes];
        prefix.CopyTo(data, 0);
        for (var i = prefix.Length; i < data.Length; i++)
        {
            data[i] = (byte)((i * 17 + 3) & 0xFF);
        }
        return data;
    }

    private static async Task<byte[]> DownloadBytesAsync(Dfs.Client.Core.DfsClient client, string path, int version)
    {
        using var ms = new MemoryStream();
        await client.DownloadFileAsync(path, ms, version).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static long ReadSnapshotLastSeq(string snapshotMetaPath)
    {
        var json = File.ReadAllText(snapshotMetaPath, Encoding.UTF8);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("lastSeq").GetInt64();
    }

    private static long ReadMaxOpLogSeq(string opLogPath)
    {
        long maxSeq = 0;
        foreach (var line in File.ReadLines(opLogPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var seq = doc.RootElement.GetProperty("seq").GetInt64();
            if (seq > maxSeq) maxSeq = seq;
        }
        return maxSeq;
    }

    /// <summary>
    /// T-01: Restart Metadata Server and verify folders, file versions, and file contents remain intact.
    /// (User and grant persistence via TCP CreateUser/CreateGrant is blocked until MetadataServerHost
    /// supports admin operations.)
    /// </summary>
    [Fact]
    public async Task T01_RestartMetadataServer_PreservesFoldersAndFileVersions()
    {
        await using var fixture = new RestartableClusterFixture(snapshotIntervalOps: 10);
        await fixture.InitializeAsync();

        var rootFolder = $"/t01-root-{Guid.NewGuid():N}";
        var subFolder = $"{rootFolder}/sub";
        var filePath = $"{subFolder}/report.bin";

        var v1Bytes = MakePayload("t01-v1");
        var v2Bytes = MakePayload("t01-v2-updated", extraBytes: 512);
        var v1Sha = ComputeSha256Hex(v1Bytes);
        var v2Sha = ComputeSha256Hex(v2Bytes);

        // 1. Create folder hierarchy and upload two versions before restart
        await using (var client = await fixture.CreateAdminClientAsync())
        {
            await client.CreateFolderAsync(rootFolder);
            await client.CreateFolderAsync(subFolder);

            using (var s1 = new MemoryStream(v1Bytes))
            {
                var c1 = await client.UploadFileAsync(filePath, s1, baseVersion: 0);
                Assert.Equal(1, c1.Version);
            }

            using (var s2 = new MemoryStream(v2Bytes))
            {
                var c2 = await client.UploadFileAsync(filePath, s2, baseVersion: 1);
                Assert.Equal(2, c2.Version);
            }
        }

        // 2. Restart Metadata Server on the same DATA_DIR and LISTEN_PORT
        await fixture.RestartMetadataServerAsync();

        // 3. Reconnect and verify folders, versions, and chunk data are preserved
        await using (var clientAfter = await fixture.CreateAdminClientAsync())
        {
            var servers = await clientAfter.ClusterStatusAsync();
            Assert.True(servers.Count(s => s.Status == DataServerStatus.Alive) >= 2);

            var rootStat = await clientAfter.StatAsync(rootFolder);
            Assert.Equal(ItemKind.Folder, rootStat.Kind);

            var subStat = await clientAfter.StatAsync(subFolder);
            Assert.Equal(ItemKind.Folder, subStat.Kind);

            var children = await clientAfter.ListDirAsync(subFolder);
            Assert.Single(children);
            Assert.Equal("report.bin", children[0].Name);

            var fileStat = await clientAfter.StatAsync(filePath);
            Assert.Equal(ItemKind.File, fileStat.Kind);
            Assert.Equal(2, fileStat.CurrentVersion);
            Assert.Equal(v2Bytes.Length, fileStat.Size);

            var versions = await clientAfter.ListVersionsAsync(filePath);
            Assert.Equal(2, versions.Count);
            Assert.Equal(2, versions[0].Version);
            Assert.Equal(1, versions[1].Version);

            var dl1 = await DownloadBytesAsync(clientAfter, filePath, version: 1);
            Assert.Equal(v1Bytes, dl1);
            Assert.Equal(v1Sha, ComputeSha256Hex(dl1));

            var dl2 = await DownloadBytesAsync(clientAfter, filePath, version: 2);
            Assert.Equal(v2Bytes, dl2);
            Assert.Equal(v2Sha, ComputeSha256Hex(dl2));
        }
    }

    /// <summary>
    /// T-02: Delete SQLite database and its sidecars while Metadata Server is stopped,
    /// then restart and verify state is rebuilt from snapshot + op log.
    /// </summary>
    [Fact]
    public async Task T02_DeleteSqliteDatabaseAndSidecars_RestartRebuildsFromSnapshotAndOpLog()
    {
        await using var fixture = new RestartableClusterFixture(snapshotIntervalOps: 30);
        await fixture.InitializeAsync();

        var rootFolder = $"/t02-root-{Guid.NewGuid():N}";
        var preSnapFolder = $"{rootFolder}/pre-snap";
        var preSnapFile = $"{preSnapFolder}/snap.bin";
        var postSnapFolder = $"{rootFolder}/post-snap";
        var postSnapFile = $"{postSnapFolder}/oplog.bin";

        var snapV1 = MakePayload("t02-snap-v1");
        var snapV2 = MakePayload("t02-snap-v2", extraBytes: 384);
        var postV1 = MakePayload("t02-post-v1");
        var postV2 = MakePayload("t02-post-v2", extraBytes: 640);

        long preSnapSnapshotSeq;

        await using (var client = await fixture.CreateAdminClientAsync())
        {
            // 1. Pre-snapshot operations: create folders and upload 2 versions
            await client.CreateFolderAsync(rootFolder);
            await client.CreateFolderAsync(preSnapFolder);

            using (var s1 = new MemoryStream(snapV1))
            {
                Assert.Equal(1, (await client.UploadFileAsync(preSnapFile, s1, baseVersion: 0)).Version);
            }
            using (var s2 = new MemoryStream(snapV2))
            {
                Assert.Equal(2, (await client.UploadFileAsync(preSnapFile, s2, baseVersion: 1)).Version);
            }

            // Ensure the first automatic snapshot has been written
            for (var i = 0; i < 30 && !File.Exists(fixture.SnapshotMetaPath); i++)
            {
                await client.CreateFolderAsync($"{preSnapFolder}/pad-{i}");
            }

            Assert.True(File.Exists(fixture.SnapshotDbPath), "Expected snapshot.db to exist before post-snapshot ops.");
            Assert.True(File.Exists(fixture.SnapshotMetaPath), "Expected snapshot.meta.json to exist before post-snapshot ops.");
            preSnapSnapshotSeq = ReadSnapshotLastSeq(fixture.SnapshotMetaPath);

            // 2. Post-snapshot operations: fewer than snapshotIntervalOps so they remain only in oplog.jsonl
            await client.CreateFolderAsync(postSnapFolder);
            using (var p1 = new MemoryStream(postV1))
            {
                Assert.Equal(1, (await client.UploadFileAsync(postSnapFile, p1, baseVersion: 0)).Version);
            }
            using (var p2 = new MemoryStream(postV2))
            {
                Assert.Equal(2, (await client.UploadFileAsync(postSnapFile, p2, baseVersion: 1)).Version);
            }
        }

        // 3. Stop Metadata Server, verify op log has entries newer than snapshot, and delete SQLite DB + sidecars
        await fixture.StopMetadataServerAsync();

        Assert.True(File.Exists(fixture.OpLogPath), "Expected oplog.jsonl to exist.");
        var snapshotSeqBeforeRestart = ReadSnapshotLastSeq(fixture.SnapshotMetaPath);
        Assert.Equal(preSnapSnapshotSeq, snapshotSeqBeforeRestart);
        var opLogMaxSeq = ReadMaxOpLogSeq(fixture.OpLogPath);
        Assert.True(
            opLogMaxSeq > snapshotSeqBeforeRestart,
            $"Expected oplog.jsonl max seq ({opLogMaxSeq}) > snapshot lastSeq ({snapshotSeqBeforeRestart}) so recovery exercises both snapshot and op log.");

        fixture.DeleteMetadataDatabaseFiles();
        Assert.False(File.Exists(fixture.MetadataDatabasePath));
        Assert.False(File.Exists(fixture.MetadataDatabasePath + "-wal"));
        Assert.False(File.Exists(fixture.MetadataDatabasePath + "-shm"));

        // 4. Restart Metadata Server and verify SQLite DB is rebuilt from snapshot + op log
        await fixture.StartMetadataServerAsync();
        Assert.True(File.Exists(fixture.MetadataDatabasePath), "Expected metadata.db to be recreated on startup.");

        await using (var clientAfter = await fixture.CreateAdminClientAsync())
        {
            var servers = await clientAfter.ClusterStatusAsync();
            Assert.True(servers.Count(s => s.Status == DataServerStatus.Alive) >= 2);

            // Verify pre-snapshot state (restored from snapshot.db)
            Assert.Equal(ItemKind.Folder, (await clientAfter.StatAsync(preSnapFolder)).Kind);
            var preVersions = await clientAfter.ListVersionsAsync(preSnapFile);
            Assert.Equal(2, preVersions.Count);
            Assert.Equal(snapV1, await DownloadBytesAsync(clientAfter, preSnapFile, 1));
            Assert.Equal(snapV2, await DownloadBytesAsync(clientAfter, preSnapFile, 2));

            // Verify post-snapshot state (replayed from oplog.jsonl)
            Assert.Equal(ItemKind.Folder, (await clientAfter.StatAsync(postSnapFolder)).Kind);
            var postVersions = await clientAfter.ListVersionsAsync(postSnapFile);
            Assert.Equal(2, postVersions.Count);
            Assert.Equal(postV1, await DownloadBytesAsync(clientAfter, postSnapFile, 1));
            Assert.Equal(postV2, await DownloadBytesAsync(clientAfter, postSnapFile, 2));
        }
    }
}
