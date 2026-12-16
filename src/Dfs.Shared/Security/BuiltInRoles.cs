namespace Dfs.Shared.Security;

/// <summary>Names and fixed ids of the built-in roles, as in docs/rbac.md.</summary>
public static class BuiltInRoles
{
    /// <summary>Name of the system role with all permissions.</summary>
    public const string Admin = "Admin";
    /// <summary>Name of the system role with cluster.view and audit.view.</summary>
    public const string Auditor = "Auditor";
    /// <summary>Name of the system role for IAM administration (users, groups, roles, grants).</summary>
    public const string IamAdmin = "IamAdmin";
    /// <summary>Name of the system role for infrastructure administration (cluster, repair, audit).</summary>
    public const string InfraAdmin = "InfraAdmin";
    /// <summary>Name of the item role with all item permissions.</summary>
    public const string Owner = "Owner";
    /// <summary>Name of the item role with list, read, write, create, rename, delete.</summary>
    public const string Editor = "Editor";
    /// <summary>Name of the item role with list and read.</summary>
    public const string Viewer = "Viewer";

    /// <summary>Name of the organization role with full management inside an organization.</summary>
    public const string OrgAdmin = "OrgAdmin";
    /// <summary>Name of the organization role with read/list access inside an organization.</summary>
    public const string OrgMember = "OrgMember";

    /// <summary>Fixed id of <see cref="Admin"/>.</summary>
    public const string AdminId = "r-admin";
    /// <summary>Fixed id of <see cref="Auditor"/>.</summary>
    public const string AuditorId = "r-auditor";
    /// <summary>Fixed id of <see cref="IamAdmin"/>.</summary>
    public const string IamAdminId = "r-iam-admin";
    /// <summary>Fixed id of <see cref="InfraAdmin"/>.</summary>
    public const string InfraAdminId = "r-infra-admin";
    /// <summary>Fixed id of <see cref="Owner"/>.</summary>
    public const string OwnerId = "r-owner";
    /// <summary>Fixed id of <see cref="Editor"/>.</summary>
    public const string EditorId = "r-editor";
    /// <summary>Fixed id of <see cref="Viewer"/>.</summary>
    public const string ViewerId = "r-viewer";
    /// <summary>Fixed id of <see cref="OrgAdmin"/>.</summary>
    public const string OrgAdminId = "r-org-admin";
    /// <summary>Fixed id of <see cref="OrgMember"/>.</summary>
    public const string OrgMemberId = "r-org-member";
}
