namespace DeskBox.Models;

// Token 标识一次归属，旧的撤销记录不能改动用户后来重新分配的文件。
public sealed record DesktopFileMember(string Path, string Token, DesktopOrganizationDestinationIdentity? Identity);
public sealed record DesktopMembershipChange(string? FromWidgetId, string? FromToken, string? ToWidgetId, string? ToToken);
