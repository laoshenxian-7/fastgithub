namespace FastGitHub.Engine;

/// <summary>把域名换成真实 IPv4 地址列表。</summary>
public interface IDnsLookup
{
    Task<IReadOnlyList<string>> ResolveAsync(string host, CancellationToken ct = default);
}
