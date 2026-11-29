namespace Kobblestone.Operator.Constants;

public static class ContainerImages
{
    public static string MinecraftServer(string? javaVersion)
        => $"itzg/minecraft-server:2026.11.1-{(javaVersion ?? "java25")}";

    /// <summary>
    /// <a href="https://github.com/kobblestoneio/obsidian">Obsidian</a>, the router of `Router`s and the proxy sidecar of `Server`s.
    /// </summary>
    public const string Obsidian = "ghcr.io/kobblestoneio/obsidian:0.3.0-alpha1";

    public const string Proxy = "itzg/mc-proxy:java25-2026.11.2";

    public const string Backup = "itzg/mc-backup:2026.11.2";

    /// <summary>
    /// SFTPGo, the file manager of `FileBrowser`s.
    /// </summary>
    public const string FileBrowser = "drakkan/sftpgo:v2.7.6";

    public const string AccountAuth = "ghcr.io/kobblestoneio/account-auth:0.2.0";

    public const string BotRunner = "ghcr.io/kobblestoneio/bot-runner:0.2.0";

    /// <summary>
    /// Used by backup, restore and cleanup Jobs for plain file operations (sh, ls, tar, mv, rm).
    /// </summary>
    public const string Ubuntu = "ubuntu:26.04";

    /// <summary>
    /// Used by backup, restore and cleanup Jobs for S3 repositories. Since 2.23.0, the AWS CLI sends checksums that many
    /// S3-compatible providers reject, so Jobs must set <c>AWS_REQUEST_CHECKSUM_CALCULATION</c> and
    /// <c>AWS_RESPONSE_CHECKSUM_VALIDATION</c> to <c>when_required</c>.
    /// </summary>
    public const string AwsCli = "amazon/aws-cli:2.42.4";
}
