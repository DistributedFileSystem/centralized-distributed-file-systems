using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dfs.Client.Desktop.ViewModels;
using Dfs.Fakes;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;
using Xunit;

namespace Dfs.Tests.Client;

public class ClusterStatusViewModelTests
{
    private static ValueList<DataServerInfo> SampleDataServers() => new(
    [
        new DataServerInfo("ds-1", "192.168.10.11:7001", DataServerStatus.Alive, 100_000, 80_000, 5, DateTime.UtcNow),
        new DataServerInfo("ds-2", "192.168.10.12:7001", DataServerStatus.Dead, 100_000, 0, 3, DateTime.UtcNow.AddSeconds(-30))
    ]);

    private static ValueList<MetadataNodeInfo> SampleMetadataNodes(string leaderId = "m1", long term = 4) => new(
    [
        new MetadataNodeInfo("m1", "192.168.10.11:7000", leaderId == "m1" ? MetadataNodeRole.Leader : MetadataNodeRole.Follower, leaderId == "m1", term),
        new MetadataNodeInfo("m2", "192.168.10.12:7000", leaderId == "m2" ? MetadataNodeRole.Leader : MetadataNodeRole.Follower, leaderId == "m2", term),
        new MetadataNodeInfo("m3", "192.168.10.13:7000", leaderId == "m3" ? MetadataNodeRole.Leader : MetadataNodeRole.Follower, leaderId == "m3", term)
    ]);

    [Fact]
    public async Task LoadClusterStatusAsync_DisplaysThreeMetadataNodes_AndIdentifiesLeader()
    {
        var stub = new StubClusterClient(() => Task.FromResult(
            new ClusterStatusResponse("req-1", SampleDataServers(), SampleMetadataNodes("m1", term: 4))));
        using var vm = new ClusterStatusViewModel(stub);

        await vm.LoadClusterStatusAsync();

        Assert.True(vm.HasMetadataNodes);
        Assert.Equal(3, vm.MetadataNodes.Count);
        Assert.Contains(vm.MetadataNodes, n => n.NodeId == "m1" && n.IsLeader && n.Role == MetadataNodeRole.Leader && n.Term == 4);
        Assert.Equal(2, vm.MetadataNodes.Count(n => !n.IsLeader && n.Role == MetadataNodeRole.Follower));
        Assert.Contains("Leader: m1 (Term 4)", vm.MetadataClusterSummaryText);
    }

    [Fact]
    public async Task LoadClusterStatusAsync_HighlightsLeaderCardDifferentlyFromFollowersAndCandidates()
    {
        var nodes = new ValueList<MetadataNodeInfo>(
        [
            new MetadataNodeInfo("m1", "192.168.10.11:7000", MetadataNodeRole.Leader, true, 5),
            new MetadataNodeInfo("m2", "192.168.10.12:7000", MetadataNodeRole.Follower, false, 5),
            new MetadataNodeInfo("m3", "192.168.10.13:7000", MetadataNodeRole.Candidate, false, 5)
        ]);
        var stub = new StubClusterClient(() => Task.FromResult(
            new ClusterStatusResponse("req-1", SampleDataServers(), nodes)));
        using var vm = new ClusterStatusViewModel(stub);

        await vm.LoadClusterStatusAsync();

        var leader = vm.MetadataNodes.Single(n => n.NodeId == "m1");
        var follower = vm.MetadataNodes.Single(n => n.NodeId == "m2");
        var candidate = vm.MetadataNodes.Single(n => n.NodeId == "m3");

        Assert.NotEqual(leader.CardBorderBrush, follower.CardBorderBrush);
        Assert.NotEqual(leader.CardBackground, follower.CardBackground);
        Assert.NotEqual(leader.RoleBadgeBackground, follower.RoleBadgeBackground);
        Assert.Equal("★ LEADER", leader.RoleText);
        Assert.Equal("FOLLOWER", follower.RoleText);
        Assert.Equal("CANDIDATE", candidate.RoleText);
        Assert.Equal("2", leader.CardBorderThickness);
        Assert.Equal("1", follower.CardBorderThickness);
    }

    [Fact]
    public async Task LoadClusterStatusAsync_InitialLoad_DoesNotShowFailoverNotification()
    {
        var stub = new StubClusterClient(() => Task.FromResult(
            new ClusterStatusResponse("req-1", SampleDataServers(), SampleMetadataNodes("m1", term: 1))));
        using var vm = new ClusterStatusViewModel(stub);

        await vm.LoadClusterStatusAsync();

        Assert.False(vm.HasLeaderChange);
        Assert.Equal("", vm.LeaderChangeMessage);
    }

    [Fact]
    public async Task LoadClusterStatusAsync_WhenLeaderChangesOnRefresh_UpdatesLeaderAndShowsNotification()
    {
        var responses = new Queue<ClusterStatusResponse>(
        [
            new ClusterStatusResponse("req-1", SampleDataServers(), SampleMetadataNodes("m1", term: 4)),
            new ClusterStatusResponse("req-2", SampleDataServers(), SampleMetadataNodes("m2", term: 5))
        ]);
        var stub = new StubClusterClient(() => Task.FromResult(responses.Dequeue()));
        using var vm = new ClusterStatusViewModel(stub);

        await vm.LoadClusterStatusAsync();
        Assert.False(vm.HasLeaderChange);
        Assert.True(vm.MetadataNodes.Single(n => n.NodeId == "m1").IsLeader);

        await vm.LoadClusterStatusAsync();

        Assert.True(vm.HasLeaderChange);
        Assert.Contains("m1", vm.LeaderChangeMessage);
        Assert.Contains("m2", vm.LeaderChangeMessage);
        Assert.Contains("Term 5", vm.LeaderChangeMessage);
        Assert.False(vm.MetadataNodes.Single(n => n.NodeId == "m1").IsLeader);
        Assert.True(vm.MetadataNodes.Single(n => n.NodeId == "m2").IsLeader);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadClusterStatusAsync_HandlesNullOrEmptyMetadataNodes_WithoutBreakingDataServers(bool useNull)
    {
        ValueList<MetadataNodeInfo>? metadataNodes = useNull ? null : new ValueList<MetadataNodeInfo>([]);
        var stub = new StubClusterClient(() => Task.FromResult(
            new ClusterStatusResponse("req-1", SampleDataServers(), metadataNodes)));
        using var vm = new ClusterStatusViewModel(stub);

        await vm.LoadClusterStatusAsync();

        Assert.False(vm.HasMetadataNodes);
        Assert.Empty(vm.MetadataNodes);
        Assert.False(vm.HasLeaderChange);
        Assert.False(vm.HasError);
        Assert.Equal(2, vm.TotalServersCount);
        Assert.Equal(1, vm.AliveServersCount);
        Assert.Equal(1, vm.DeadServersCount);
    }

    [Fact]
    public async Task LoadClusterStatusAsync_WhenClusterStatusFails_PreservesExistingDataServersAndSetsError()
    {
        var callCount = 0;
        var stub = new StubClusterClient(() =>
        {
            callCount++;
            if (callCount == 1)
            {
                return Task.FromResult(new ClusterStatusResponse("req-1", SampleDataServers(), SampleMetadataNodes("m1", term: 4)));
            }

            throw new DfsException(ErrorCode.Unavailable, "Metadata cluster unreachable");
        });
        using var vm = new ClusterStatusViewModel(stub);

        await vm.LoadClusterStatusAsync();
        Assert.Equal(2, vm.DataServers.Count);
        Assert.Equal(3, vm.MetadataNodes.Count);

        await vm.LoadClusterStatusAsync();

        Assert.True(vm.HasError);
        Assert.Contains("Unavailable", vm.ErrorMessage);
        Assert.Equal(2, vm.DataServers.Count);
        Assert.Equal(3, vm.MetadataNodes.Count);
    }

    [Fact]
    public async Task LoadClusterStatusAsync_WithFakeDfsClient_PopulatesDataServersAndMetadataNodes()
    {
        var fake = new FakeDfsClient();
        await fake.LoginAsync("demo", "demo");
        using var vm = new ClusterStatusViewModel(fake);

        await vm.LoadClusterStatusAsync();

        Assert.False(vm.HasError);
        Assert.Single(vm.DataServers);
        Assert.Equal(1, vm.TotalServersCount);
        Assert.Equal(1, vm.AliveServersCount);
        Assert.Equal(0, vm.DeadServersCount);
        Assert.Equal(3, vm.MetadataNodes.Count);
        Assert.Single(vm.MetadataNodes, n => n.IsLeader);
    }

    [Fact]
    public async Task LoadClusterStatusAsync_DisplaysSeparateHealthBadges_AndUpdatesOnRefresh()
    {
        var responses = new Queue<ClusterStatusResponse>(
        [
            new ClusterStatusResponse("req-1", SampleDataServers(), new ValueList<MetadataNodeInfo>(
            [
                new MetadataNodeInfo("m1", "192.168.10.11:7000", MetadataNodeRole.Leader, true, 4, MetadataNodeHealth.Alive),
                new MetadataNodeInfo("m2", "192.168.10.12:7000", MetadataNodeRole.Follower, false, 4, MetadataNodeHealth.Alive),
                new MetadataNodeInfo("m3", "192.168.10.13:7000", MetadataNodeRole.Follower, false, 4, MetadataNodeHealth.Alive),
            ])),
            new ClusterStatusResponse("req-2", SampleDataServers(), new ValueList<MetadataNodeInfo>(
            [
                new MetadataNodeInfo("m1", "192.168.10.11:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Down),
                new MetadataNodeInfo("m2", "192.168.10.12:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Alive),
                new MetadataNodeInfo("m3", "192.168.10.13:7000", MetadataNodeRole.Leader, true, 5, MetadataNodeHealth.Alive),
            ])),
            new ClusterStatusResponse("req-3", SampleDataServers(), new ValueList<MetadataNodeInfo>(
            [
                new MetadataNodeInfo("m1", "192.168.10.11:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Alive),
                new MetadataNodeInfo("m2", "192.168.10.12:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Unknown),
                new MetadataNodeInfo("m3", "192.168.10.13:7000", MetadataNodeRole.Leader, true, 5, MetadataNodeHealth.Alive),
            ])),
        ]);
        var stub = new StubClusterClient(() => Task.FromResult(responses.Dequeue()));
        using var vm = new ClusterStatusViewModel(stub);

        // 1. All 3 Alive
        await vm.LoadClusterStatusAsync();
        Assert.All(vm.MetadataNodes, n =>
        {
            Assert.True(n.IsAlive);
            Assert.Equal("ALIVE", n.HealthText);
        });

        // 2. m1 Down, m3 Leader Alive
        await vm.LoadClusterStatusAsync();
        var m1Down = vm.MetadataNodes.Single(n => n.NodeId == "m1");
        var m3Leader = vm.MetadataNodes.Single(n => n.NodeId == "m3");
        Assert.True(m1Down.IsDown);
        Assert.Equal("FOLLOWER", m1Down.RoleText);
        Assert.Equal("DOWN", m1Down.HealthText);
        Assert.True(m3Leader.IsLeader);
        Assert.Equal("★ LEADER", m3Leader.RoleText);
        Assert.Equal("ALIVE", m3Leader.HealthText);
        Assert.NotEqual(m1Down.HealthBadgeBackground, m3Leader.HealthBadgeBackground);

        // 3. m1 recovers to Alive; m2 has Unknown health
        await vm.LoadClusterStatusAsync();
        var m1Recovered = vm.MetadataNodes.Single(n => n.NodeId == "m1");
        var m2Unknown = vm.MetadataNodes.Single(n => n.NodeId == "m2");
        Assert.True(m1Recovered.IsAlive);
        Assert.Equal("FOLLOWER", m1Recovered.RoleText);
        Assert.Equal("ALIVE", m1Recovered.HealthText);
        Assert.Equal(MetadataNodeHealth.Unknown, m2Unknown.Health);
        Assert.Equal("UNKNOWN", m2Unknown.HealthText);
        Assert.NotEqual(m2Unknown.HealthBadgeBackground, m1Recovered.HealthBadgeBackground);
        Assert.NotEqual(m2Unknown.HealthBadgeBackground, m1Down.HealthBadgeBackground);
    }

    [Fact]
    public async Task LoadClusterStatusAsync_SetsHasQuorumWarning_WhenMajorityOfMetadataNodesAreDown()
    {
        var healthyQuorum = new ValueList<MetadataNodeInfo>(
        [
            new MetadataNodeInfo("m1", "192.168.10.11:7000", MetadataNodeRole.Leader, true, 5, MetadataNodeHealth.Alive),
            new MetadataNodeInfo("m2", "192.168.10.12:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Alive),
            new MetadataNodeInfo("m3", "192.168.10.13:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Down)
        ]);
        var lostQuorum = new ValueList<MetadataNodeInfo>(
        [
            new MetadataNodeInfo("m1", "192.168.10.11:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Alive),
            new MetadataNodeInfo("m2", "192.168.10.12:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Down),
            new MetadataNodeInfo("m3", "192.168.10.13:7000", MetadataNodeRole.Follower, false, 5, MetadataNodeHealth.Down)
        ]);

        var responses = new Queue<ClusterStatusResponse>(
        [
            new ClusterStatusResponse("req-1", SampleDataServers(), healthyQuorum),
            new ClusterStatusResponse("req-2", SampleDataServers(), lostQuorum)
        ]);

        var stub = new StubClusterClient(() => Task.FromResult(responses.Dequeue()));
        using var vm = new ClusterStatusViewModel(stub);

        await vm.LoadClusterStatusAsync();
        Assert.False(vm.HasQuorumWarning);
        Assert.Contains("khối dữ liệu", vm.ChunksSubtitle);

        await vm.LoadClusterStatusAsync();
        Assert.True(vm.HasQuorumWarning);
    }

    private sealed class StubClusterClient(Func<Task<ClusterStatusResponse>> onClusterStatusDetails) : IDfsClient
    {
        public Task<ClusterStatusResponse> ClusterStatusDetailsAsync(CancellationToken cancellationToken = default)
            => onClusterStatusDetails();

        public Task<ReplicationStatusResponse> GetReplicationStatusAsync(string fileId, int version = 0, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async Task<IReadOnlyList<DataServerInfo>> ClusterStatusAsync(CancellationToken cancellationToken = default)
            => (await ClusterStatusDetailsAsync(cancellationToken)).DataServers;

        public Task<LoginResponse> LoginAsync(string username, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LogoutAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemInfo>> ListDirAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ItemInfo> StatAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ItemInfo> CreateFolderAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ItemInfo> RenameAsync(string path, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ItemInfo> MoveAsync(string path, string newParentPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteItemAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CommitUploadResponse> UploadFileAsync(string path, Stream content, int baseVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DownloadFileAsync(string path, Stream destination, int version = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<UserInfo> CreateUserAsync(string username, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<UserInfo>> ListUsersAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetUserDisabledAsync(string userId, bool disabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResetPasswordAsync(string userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<OrganizationInfo> CreateOrganizationAsync(string name, string slug, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyList<OrganizationInfo>> ListOrganizationsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OrganizationInfo>>([]);
    public Task DeleteOrganizationAsync(string organizationId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task SetOrganizationMemberAsync(string organizationId, string userId, bool member, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<GroupInfo> CreateGroupAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetGroupMemberAsync(string groupId, string userId, bool member, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RoleInfo> CreateRoleAsync(string name, RoleScope scope, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RoleInfo> UpdateRoleAsync(string roleId, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GrantInfo> CreateGrantAsync(string roleId, SubjectType subjectType, string subjectId, string? path = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GrantInfo>> ListGrantsAsync(string? path = null, string? subjectId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeGrantAsync(string grantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(DateTime? from = null, DateTime? to = null, string? userId = null, int limit = 100, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WorkspaceInfo> GetWorkspaceInfoAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SharedFolderInfo>> ListSharedWithMeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ListShareTargetsResponse> ListShareTargetsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
