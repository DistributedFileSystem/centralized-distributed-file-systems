using Dfs.MetadataServer.Security;
using Dfs.MetadataServer.Store;
using Dfs.Shared.Commands;
using Dfs.Shared.Framing;
using Dfs.Shared.Messages;
using Dfs.Shared.Metadata;
using Dfs.Shared.Security;
using CreateGroupCommand = Dfs.Shared.Commands.CreateGroup;
using CreateGroupRequest = Dfs.Shared.Messages.CreateGroup;
using ResetPasswordCommand = Dfs.Shared.Commands.ResetPassword;
using ResetPasswordRequest = Dfs.Shared.Messages.ResetPassword;
using RevokeGrantCommand = Dfs.Shared.Commands.RevokeGrant;
using RevokeGrantRequest = Dfs.Shared.Messages.RevokeGrant;
using SetGroupMemberCommand = Dfs.Shared.Commands.SetGroupMember;
using SetGroupMemberRequest = Dfs.Shared.Messages.SetGroupMember;
using SetUserDisabledCommand = Dfs.Shared.Commands.SetUserDisabled;
using SetUserDisabledRequest = Dfs.Shared.Messages.SetUserDisabled;

namespace Dfs.MetadataServer.Handlers;

/// <summary>Handles user, group, and grant administration protocol requests.</summary>
public sealed class AdminHandler
{
    private readonly IMetadataStore _store;
    private readonly IAuthorizer _authorizer;
    private readonly SessionService _sessions;
    private readonly UserCredentialService _credentials;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of <see cref="AdminHandler"/>.</summary>
    public AdminHandler(
        IMetadataStore store,
        IAuthorizer authorizer,
        SessionService sessions,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _authorizer = authorizer ?? throw new ArgumentNullException(nameof(authorizer));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _credentials = new UserCredentialService(_store);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Returns true when <paramref name="type"/> is an admin user, group, or grant message type.</summary>
    public static bool CanHandle(MessageType type) => type is
        MessageType.CreateUser or
        MessageType.ListUsers or
        MessageType.SetUserDisabled or
        MessageType.ResetPassword or
        MessageType.CreateGroup or
        MessageType.ListGroups or
        MessageType.SetGroupMember or
        MessageType.CreateGrant or
        MessageType.ListGrants or
        MessageType.RevokeGrant;

    /// <summary>Executes an admin request frame and returns its serialized response frame.</summary>
    public async Task<RawFrame> HandleAsync(RawFrame frame, CancellationToken cancellationToken = default)
    {
        return frame.Type switch
        {
            MessageType.CreateUser => await HandleCreateUserAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.ListUsers => await HandleListUsersAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.SetUserDisabled => await HandleSetUserDisabledAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.ResetPassword => await HandleResetPasswordAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.CreateGroup => await HandleCreateGroupAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.ListGroups => await HandleListGroupsAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.SetGroupMember => await HandleSetGroupMemberAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.CreateGrant => await HandleCreateGrantAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.ListGrants => await HandleListGrantsAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            MessageType.RevokeGrant => await HandleRevokeGrantAsync(frame.Payload, cancellationToken).ConfigureAwait(false),
            _ => throw new DfsException(ErrorCode.BadRequest, $"Unsupported admin message {frame.Type}."),
        };
    }

    private async Task<RawFrame> HandleCreateUserAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<Dfs.Shared.Messages.CreateUser>(payload.Span);
        RequireRequestId(request.RequestId);
        await RequireAuthorizedAsync(request.Session, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
            throw new DfsException(ErrorCode.BadRequest, "Username and password are required.");

        var userId = "u-" + Guid.NewGuid().ToString("N");
        var result = await _credentials.CreateUserAsync(
            userId, request.Username, request.Password, _timeProvider.GetUtcNow().UtcDateTime, cancellationToken)
            .ConfigureAwait(false);
        ThrowIfFailed(result, "Failed to create user.");

        var user = new UserInfo(userId, request.Username, false, new ValueList<string>());
        return Serialize(MessageType.CreateUserResponse, new CreateUserResponse(request.RequestId, user));
    }

    private async Task<RawFrame> HandleListUsersAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<ListUsers>(payload.Span);
        RequireRequestId(request.RequestId);
        await RequireAuthorizedAsync(request.Session, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);

        var users = await _store.ListUsersAsync(cancellationToken).ConfigureAwait(false);
        return Serialize(MessageType.ListUsersResponse, new ListUsersResponse(request.RequestId, new ValueList<UserInfo>(users)));
    }

    private async Task<RawFrame> HandleSetUserDisabledAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<SetUserDisabledRequest>(payload.Span);
        RequireRequestId(request.RequestId);
        await RequireAuthorizedAsync(request.Session, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.UserId))
            throw new DfsException(ErrorCode.BadRequest, "UserId must not be empty.");

        var result = await _store.SubmitAsync(
            new SetUserDisabledCommand(request.UserId, request.Disabled, _timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(result, "Failed to update user status.");

        return Serialize(MessageType.SetUserDisabledResponse, new SetUserDisabledResponse(request.RequestId));
    }

    private async Task<RawFrame> HandleResetPasswordAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<ResetPasswordRequest>(payload.Span);
        RequireRequestId(request.RequestId);
        await RequireAuthorizedAsync(request.Session, Permission.UserManage, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.UserId) || string.IsNullOrEmpty(request.NewPassword))
            throw new DfsException(ErrorCode.BadRequest, "UserId and new password are required.");

        var (hash, salt) = PasswordHasher.HashPassword(request.NewPassword);
        var result = await _store.SubmitAsync(
            new ResetPasswordCommand(request.UserId, hash, salt, _timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(result, "Failed to reset password.");

        return Serialize(MessageType.ResetPasswordResponse, new ResetPasswordResponse(request.RequestId));
    }

    private async Task<RawFrame> HandleCreateGroupAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<CreateGroupRequest>(payload.Span);
        RequireRequestId(request.RequestId);
        await RequireAuthorizedAsync(request.Session, Permission.GroupManage, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new DfsException(ErrorCode.BadRequest, "Group name must not be empty.");

        var groupId = "g-" + Guid.NewGuid().ToString("N");
        var result = await _store.SubmitAsync(
            new CreateGroupCommand(groupId, request.Name, _timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(result, "Failed to create group.");

        var group = new GroupInfo(groupId, request.Name, new ValueList<string>());
        return Serialize(MessageType.CreateGroupResponse, new CreateGroupResponse(request.RequestId, group));
    }

    private async Task<RawFrame> HandleListGroupsAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<ListGroups>(payload.Span);
        RequireRequestId(request.RequestId);
        await RequireAuthorizedAsync(request.Session, Permission.GroupManage, null, cancellationToken).ConfigureAwait(false);

        var groups = await _store.ListGroupsAsync(cancellationToken).ConfigureAwait(false);
        return Serialize(MessageType.ListGroupsResponse, new ListGroupsResponse(request.RequestId, new ValueList<GroupInfo>(groups)));
    }

    private async Task<RawFrame> HandleSetGroupMemberAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<SetGroupMemberRequest>(payload.Span);
        RequireRequestId(request.RequestId);
        await RequireAuthorizedAsync(request.Session, Permission.GroupManage, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.GroupId) || string.IsNullOrWhiteSpace(request.UserId))
            throw new DfsException(ErrorCode.BadRequest, "GroupId and UserId are required.");

        var result = await _store.SubmitAsync(
            new SetGroupMemberCommand(request.GroupId, request.UserId, request.Member, _timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(result, "Failed to update group membership.");

        return Serialize(MessageType.SetGroupMemberResponse, new SetGroupMemberResponse(request.RequestId));
    }

    private async Task<RawFrame> HandleCreateGrantAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<CreateGrant>(payload.Span);
        RequireRequestId(request.RequestId);

        string? itemId = null;
        string? normalizedPath = null;
        if (request.Path is not null)
        {
            (itemId, normalizedPath) = await ResolveItemPathAsync(request.Path, cancellationToken).ConfigureAwait(false);
            await RequireAuthorizedAsync(request.Session, Permission.ItemShare, itemId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await RequireAuthorizedAsync(request.Session, Permission.RoleManage, null, cancellationToken).ConfigureAwait(false);
        }

        var grantId = "gr-" + Guid.NewGuid().ToString("N");
        var result = await _store.SubmitAsync(
            new SetGrant(grantId, request.RoleId, request.SubjectType, request.SubjectId, itemId, _timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(result, "Failed to create grant.");

        var grant = new GrantInfo(grantId, request.RoleId, request.SubjectType, request.SubjectId, normalizedPath, itemId);
        return Serialize(MessageType.CreateGrantResponse, new CreateGrantResponse(request.RequestId, grant));
    }

    private async Task<RawFrame> HandleListGrantsAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<ListGrants>(payload.Span);
        RequireRequestId(request.RequestId);

        string? itemId = null;
        if (request.Path is not null)
        {
            (itemId, _) = await ResolveItemPathAsync(request.Path, cancellationToken).ConfigureAwait(false);
            await RequireAuthorizedAsync(request.Session, Permission.ItemShare, itemId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await RequireAuthorizedAsync(request.Session, Permission.RoleManage, null, cancellationToken).ConfigureAwait(false);
        }

        var grants = await _store.ListGrantsAsync(itemId, request.SubjectId, systemOnly: false, cancellationToken).ConfigureAwait(false);
        return Serialize(MessageType.ListGrantsResponse, new ListGrantsResponse(request.RequestId, new ValueList<GrantInfo>(grants)));
    }

    private async Task<RawFrame> HandleRevokeGrantAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var request = FrameSerialization.DeserializeJson<RevokeGrantRequest>(payload.Span);
        RequireRequestId(request.RequestId);
        if (string.IsNullOrWhiteSpace(request.GrantId))
            throw new DfsException(ErrorCode.BadRequest, "GrantId must not be empty.");

        var grants = await _store.ListGrantsAsync(null, null, systemOnly: false, cancellationToken).ConfigureAwait(false);
        var targetGrant = grants.FirstOrDefault(g => g.Id == request.GrantId);
        if (targetGrant is null)
            throw new DfsException(ErrorCode.NotFound, "Grant not found.");

        if (targetGrant.ItemId is null)
            await RequireAuthorizedAsync(request.Session, Permission.RoleManage, null, cancellationToken).ConfigureAwait(false);
        else
            await RequireAuthorizedAsync(request.Session, Permission.ItemShare, targetGrant.ItemId, cancellationToken).ConfigureAwait(false);

        var result = await _store.SubmitAsync(
            new RevokeGrantCommand(request.GrantId, _timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(result, "Failed to revoke grant.");

        return Serialize(MessageType.RevokeGrantResponse, new RevokeGrantResponse(request.RequestId));
    }

    private async Task<(string ItemId, string NormalizedPath)> ResolveItemPathAsync(string path, CancellationToken cancellationToken)
    {
        if (!NamespacePath.TryParseAbsolute(path, out var segments))
            throw new DfsException(ErrorCode.BadRequest, $"Invalid path '{path}'.");
        if (segments.Length == 0)
            return (SqliteMetadataState.RootId, "/");

        var normalizedPath = "/" + string.Join('/', segments);
        var item = await _store.FindItemByPathAsync(normalizedPath, cancellationToken).ConfigureAwait(false)
            ?? throw new DfsException(ErrorCode.NotFound, $"Path '{normalizedPath}' not found.");
        return (item.Id, normalizedPath);
    }

    private async Task RequireAuthorizedAsync(string session, string permission, string? itemId, CancellationToken cancellationToken)
    {
        var user = await _sessions.RequireActiveUserAsync(session, cancellationToken).ConfigureAwait(false);
        var decision = await _authorizer.AuthorizeAsync(user.Id, permission, itemId, cancellationToken).ConfigureAwait(false);
        if (!decision.Allowed)
            throw new DfsException(ErrorCode.Forbidden, decision.Reason);
    }

    private static void RequireRequestId(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId))
            throw new DfsException(ErrorCode.BadRequest, "RequestId must not be empty.");
    }

    private static void ThrowIfFailed(CommandResult result, string fallbackMessage)
    {
        if (!result.Success)
            throw new DfsException(result.Error ?? ErrorCode.Internal, result.Message ?? fallbackMessage, result.Details);
    }

    private static RawFrame Serialize<T>(MessageType type, T message) =>
        new(type, FrameSerialization.SerializeJson(message));
}
