using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Lanyard.Application.Services.Demo;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Agents;

// RegistrationId is set when the app registered itself here rather than having an address of its own.
public record AgentClientInfo(string Name, List<string> RedirectUris, Guid? RegistrationId);

public interface IAgentClientResolver
{
    Task<Result<AgentClientInfo>> ResolveAsync(string? clientId, string ownHost, CancellationToken cancellationToken = default);
}

// Finds out which app a client id belongs to. Either it registered here, or the id is the web address
// of a document describing it (OAuth Client ID Metadata Document), which is what Claude uses.
//
// Fetching an address somebody else chose is the risky part, so: https only, public internet only
// (PublicAddressGuard), no redirects, small and quick. Only a signed-in person who may use AI agents
// can cause a fetch.
public class AgentClientResolver(
    ISystemDbContextFactory systemFactory, IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<AgentClientResolver> logger) : IAgentClientResolver
{
    public const string HttpClientName = "agent-client-metadata";
    public const int MaxDocumentBytes = 5 * 1024;

    private const string PublicClient = "none";
    private static readonly TimeSpan DefaultCacheTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxCacheTime = TimeSpan.FromHours(1);

    public static SocketsHttpHandler CreateHandler()
    {
        SocketsHttpHandler handler = PublicAddressGuard.CreateHandler();
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;

        return handler;
    }

    public async Task<Result<AgentClientInfo>> ResolveAsync(string? clientId, string ownHost, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(clientId) || clientId.Length > AgentOAuthClient.MaxClientIdLength)
        {
            return Result<AgentClientInfo>.Fail(AgentOAuthErrors.InvalidClient);
        }

        if (Guid.TryParseExact(clientId, "N", out Guid registrationId))
        {
            await using ApplicationDbContext ctx = await systemFactory.CreateDbContextAsync(cancellationToken);

            AgentOAuthClient? registered = await ctx.AgentOAuthClients
                .AsNoTracking()
                .TagWith("A self-registered AI app by its client id, for the page asking to connect it")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == registrationId, cancellationToken);

            return registered is null
                ? Result<AgentClientInfo>.Fail(AgentOAuthErrors.InvalidClient)
                : Result<AgentClientInfo>.Ok(new AgentClientInfo(registered.Name, registered.RedirectUris, registered.Id));
        }

        if (!TryParseClientAddress(clientId, ownHost, out Uri? address))
        {
            return Result<AgentClientInfo>.Fail(AgentOAuthErrors.InvalidClient);
        }

        string cacheKey = $"agent-client:{clientId}";

        if (cache.TryGetValue(cacheKey, out AgentClientInfo? cached) && cached is not null)
        {
            return Result<AgentClientInfo>.Ok(cached);
        }

        try
        {
            using HttpClient http = httpClientFactory.CreateClient(HttpClientName);
            using HttpRequestMessage message = new(HttpMethod.Get, address);
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            // Buffers the body, and fails past the client's size limit.
            using HttpResponseMessage response = await http.SendAsync(message, cancellationToken);

            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                throw new HttpRequestException($"it answered {(int)response.StatusCode}");
            }

            AgentClientInfo client = Parse(clientId, address, await response.Content.ReadAsByteArrayAsync(cancellationToken));
            CacheControlHeaderValue? caching = response.Headers.CacheControl;
            TimeSpan keepFor = caching?.NoStore == true || caching?.NoCache == true ? TimeSpan.Zero : caching?.MaxAge ?? DefaultCacheTime;

            if (keepFor > TimeSpan.Zero)
            {
                cache.Set(cacheKey, client, keepFor < MaxCacheTime ? keepFor : MaxCacheTime);
            }

            return Result<AgentClientInfo>.Ok(client);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Couldn't use the AI app description at {ClientId}: {Reason}", clientId, ex.Message);

            return Result<AgentClientInfo>.Fail(AgentOAuthErrors.InvalidClient);
        }
    }

    // A name to show a person: one line, no invisible or direction-changing characters that could make
    // it read as something else.
    // What the app calls itself or, if that's nothing usable, the website it's at.
    public static string CleanName(string? name, string website)
    {
        string cleaned = CleanName(name);

        return cleaned.Length > 0 ? cleaned : CleanName(website);
    }

    // By whole characters rather than chars, so an emoji at the limit isn't cut in half: Postgres won't
    // store half of one.
    private static string CleanName(string? name)
    {
        StringBuilder cleaned = new();

        foreach (Rune x in (name ?? string.Empty).Trim().EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(x) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse)
            {
                continue;
            }

            if (cleaned.Length + x.Utf16SequenceLength > AgentAccessKey.MaxNameLength)
            {
                break;
            }

            cleaned.Append(x.ToString());
        }

        return cleaned.ToString().Trim();
    }

    private static bool TryParseClientAddress(string clientId, string ownHost, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? address)
    {
        address = null;

        return clientId.StartsWith("https://", StringComparison.Ordinal)
            && clientId.All(x => x is > ' ' and <= '~') && !clientId.Contains('\\') && !clientId.Contains('#')
            && Uri.TryCreate(clientId, UriKind.Absolute, out address)
            && address.UserInfo.Length == 0
            && address.AbsolutePath != "/"
            && !address.Host.Equals(ownHost, StringComparison.OrdinalIgnoreCase)
            // Catches dot segments, which Uri would quietly resolve: the id has to be the address itself.
            && address.AbsoluteUri == clientId;
    }

    private static AgentClientInfo Parse(string clientId, Uri address, byte[] json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object || Text(root, "client_id") != clientId)
        {
            throw new JsonException("its client_id isn't the address it was fetched from");
        }

        if (root.TryGetProperty("client_secret", out _) || root.TryGetProperty("client_secret_expires_at", out _))
        {
            throw new JsonException("it contains a client secret");
        }

        // Lanyard only knows apps that prove themselves with PKCE and hold no secret.
        List<string>? methods = Texts(root, "token_endpoint_auth_methods_supported");

        if (methods is not null ? !methods.Contains(PublicClient) : (Text(root, "token_endpoint_auth_method") ?? PublicClient) != PublicClient)
        {
            throw new JsonException("it needs a way of signing in that Lanyard doesn't support");
        }

        List<string> redirectUris = Texts(root, "redirect_uris") ?? [];

        if (redirectUris.Count == 0)
        {
            throw new JsonException("it has no redirect_uris");
        }

        return new AgentClientInfo(CleanName(Text(root, "client_name"), address.Host), redirectUris, null);
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<string>? Texts(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)]
            : null;
}
