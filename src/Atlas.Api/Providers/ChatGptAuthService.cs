using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Atlas.Api.Providers;

public sealed record ChatGptConnectionStatus(bool Connected, string? Email, bool PlanEnabled, string Detail);

internal sealed record SavedRegistration(
    string ClientId, string Subject, string? Email, string? AccessToken, string? RefreshToken,
    string? IdToken, string[] Scopes, DateTimeOffset ExpiresAt);
internal sealed record CredentialVault(string HostId, string? ActiveClientId, List<SavedRegistration> Registrations);
internal sealed record OAuthAttempt(string State, string Nonce, string Verifier, string RedirectUri,
    string? ClientId, string? ExpectedSubject, DateTimeOffset ExpiresAt);

/// <summary>Official public-client SIWC: dynamic registration, PKCE, OIDC validation, renewal, and revocation.</summary>
public sealed class ChatGptAuthService
{
    private const string Issuer = "https://auth.openai.com";
    private const string AuthorizeEndpoint = Issuer + "/api/accounts/authorize";
    private const string TokenEndpoint = Issuer + "/api/accounts/oauth/token";
    private const string Resource = "https://api.openai.com/v1";
    private const string RequiredScope = "chatgpt.tokens.use.direct";
    private const string RequestedScopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private readonly HttpClient _http;
    private readonly IDataProtector _protector;
    private readonly string _vaultPath;
    private readonly string _callback;
    private readonly string _ui;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, OAuthAttempt> _attempts = new();
    private readonly ConfigurationManager<OpenIdConnectConfiguration> _oidc;
    private CredentialVault _vault;
    private string? _lastError;
    private CancellationTokenSource _sessionLifetime = new();
    public CancellationToken SessionCancellation => _sessionLifetime.Token;

    public ChatGptAuthService(IHttpClientFactory httpFactory, IDataProtectionProvider protection,
        ProviderSettings settings, IConfiguration configuration, TimeProvider? clock = null)
    {
        _http = httpFactory.CreateClient("provider-auth");
        _clock = clock ?? TimeProvider.System;
        _protector = protection.CreateProtector("ResearchAtlas.ChatGPT.Credentials.v1");
        _vaultPath = Path.Combine(settings.DataDirectory, "chatgpt-credentials.protected");
        _callback = configuration["ChatGPT:CallbackUrl"] ?? "http://127.0.0.1:5188/auth/callback";
        _ui = configuration["ChatGPT:UiUrl"] ?? "http://127.0.0.1:5173/";
        ValidateLocalUrls(_callback, _ui);
        _oidc = new ConfigurationManager<OpenIdConnectConfiguration>(
            Issuer + "/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever(_http) { RequireHttps = true });
        _vault = File.Exists(_vaultPath)
            ? JsonSerializer.Deserialize<CredentialVault>(_protector.Unprotect(File.ReadAllText(_vaultPath)))
                ?? throw new InvalidDataException("The ChatGPT credential vault is invalid.")
            : new("urn:uuid:" + Guid.NewGuid(), null, []);
        if (!File.Exists(_vaultPath)) SaveVault();
    }

    public ChatGptConnectionStatus Status
    {
        get
        {
            var registration = ActiveRegistration;
            var connected = registration?.AccessToken is not null;
            var enabled = connected && registration!.Scopes.Contains(RequiredScope, StringComparer.Ordinal);
            return new(connected, registration?.Email, enabled,
                _lastError ?? (enabled
                    ? "Connected. Eligible requests use this ChatGPT account's plan allowance."
                    : connected ? "Signed in, but permission to use the ChatGPT plan was not granted."
                    : "Connect a ChatGPT account to use its eligible plan allowance. No model calls run until a live provider is selected."));
        }
    }

    public string UiRedirect(string result) => QueryHelpers.AddQueryString(_ui, "auth", result);
    private SavedRegistration? ActiveRegistration => _vault.Registrations.FirstOrDefault(x => x.ClientId == _vault.ActiveClientId);

    public (string AuthorizationUrl, string State) BeginSignIn(bool newAccount)
    {
        foreach (var stale in _attempts.Where(x => x.Value.ExpiresAt < _clock.GetUtcNow()))
            _attempts.TryRemove(stale.Key, out _);
        if (_attempts.Count >= 10) throw new ProviderException("A sign-in is already in progress. Finish it or wait ten minutes.", 429);
        var prior = newAccount ? null : ActiveRegistration;
        var state = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var nonce = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(64));
        var attempt = new OAuthAttempt(state, nonce, verifier, _callback, prior?.ClientId,
            prior?.Subject, _clock.GetUtcNow().AddMinutes(10));
        _attempts[state] = attempt;
        var parameters = new Dictionary<string, string?>
        {
            ["client_id"] = prior?.ClientId ?? "dynamic_agent_client",
            ["ext_agent_host_id"] = _vault.HostId,
            ["response_type"] = "code", ["redirect_uri"] = _callback,
            ["scope"] = RequestedScopes, ["resource"] = Resource,
            ["state"] = state, ["nonce"] = nonce, ["code_challenge_method"] = "S256",
            ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        };
        if (prior is null) parameters["agent_name_hint"] = "Research Atlas";
        // Deliberately omit id_token_hint: an authorization URL can travel through browser/proxy logs.
        // The user still chooses the registered account in OpenAI's normal account selector.
        _lastError = null;
        return (QueryHelpers.AddQueryString(AuthorizeEndpoint, parameters), state);
    }

    public async Task CompleteSignInAsync(string? state, string? cookieState, string? code,
        string? suppliedClientId, string? error, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(state) || string.IsNullOrWhiteSpace(cookieState) ||
            !FixedEquals(state, cookieState) || !_attempts.TryRemove(state, out var attempt) ||
            attempt.ExpiresAt < _clock.GetUtcNow())
            throw Failure("The sign-in attempt expired or did not match this browser. Start again.", 400);
        if (!string.IsNullOrEmpty(error))
            throw Failure(error == "access_denied" ? "ChatGPT sign-in or plan usage was declined." : "ChatGPT sign-in did not complete.", 400);
        if (string.IsNullOrWhiteSpace(code) || code.Length > 8192)
            throw Failure("The ChatGPT callback did not contain a valid authorization code.", 400);
        var clientId = attempt.ClientId ?? suppliedClientId;
        if (string.IsNullOrWhiteSpace(clientId) || clientId == "dynamic_agent_client" || clientId.Length > 512 ||
            (attempt.ClientId is not null && suppliedClientId is not null && !FixedEquals(attempt.ClientId, suppliedClientId)))
            throw Failure("The callback returned an unexpected client registration. Start sign-in again.", 400);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var token = await PostTokenAsync(new()
            {
                ["grant_type"] = "authorization_code", ["client_id"] = clientId,
                ["code"] = code, ["code_verifier"] = attempt.Verifier,
                ["redirect_uri"] = attempt.RedirectUri, ["resource"] = Resource
            }, cancellationToken);
            var idToken = GetRequired(token.RootElement, "id_token");
            var oidc = await _oidc.GetConfigurationAsync(cancellationToken);
            if (!string.Equals(oidc.Issuer, Issuer, StringComparison.Ordinal))
                throw Failure("OpenAI identity discovery returned an unexpected issuer.", 502);
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            System.Security.Claims.ClaimsPrincipal principal;
            try
            {
                principal = handler.ValidateToken(idToken, new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true, IssuerSigningKeys = oidc.SigningKeys,
                    ValidateIssuer = true, ValidIssuer = Issuer,
                    ValidateAudience = true, ValidAudience = clientId,
                    RequireSignedTokens = true, RequireExpirationTime = true, ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(60), ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
                }, out _);
            }
            catch (SecurityTokenException)
            {
                _oidc.RequestRefresh();
                throw Failure("The ChatGPT identity token could not be verified. Start sign-in again.", 401);
            }
            var nonce = principal.FindFirst("nonce")?.Value;
            var subject = principal.FindFirst("sub")?.Value;
            if (nonce is null || !FixedEquals(nonce, attempt.Nonce) || string.IsNullOrWhiteSpace(subject) ||
                (attempt.ExpectedSubject is not null && !FixedEquals(attempt.ExpectedSubject, subject)))
                throw Failure("The verified ChatGPT identity does not match this sign-in attempt.", 401);
            var record = RegistrationFromToken(token.RootElement, clientId, subject,
                principal.FindFirst("email")?.Value, null, _clock.GetUtcNow());
            var registrations = _vault.Registrations.Where(x => x.ClientId != clientId).ToList();
            registrations.Add(record);
            _vault = _vault with { ActiveClientId = clientId, Registrations = registrations };
            SaveVault();
            _sessionLifetime.Cancel();
            _sessionLifetime = new();
            _lastError = record.Scopes.Contains(RequiredScope, StringComparer.Ordinal) ? null
                : "Signed in, but permission to use the ChatGPT plan was not granted. Use Connect again to request it.";
        }
        finally { _gate.Release(); }
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var active = ActiveRegistration;
            if (active?.AccessToken is null)
                throw Failure("Connect your ChatGPT account in Settings before running live research.", 409);
            if (!active.Scopes.Contains(RequiredScope, StringComparer.Ordinal))
                throw Failure("This sign-in does not grant ChatGPT plan usage. Reconnect and grant permission, or select another provider.", 403);
            if (active.ExpiresAt > _clock.GetUtcNow().AddMinutes(2)) return active.AccessToken;
            if (active.RefreshToken is null)
                throw Failure("The ChatGPT session expired. Connect again to continue.", 401);
            using var token = await PostTokenAsync(new()
            {
                ["grant_type"] = "refresh_token", ["client_id"] = active.ClientId,
                ["refresh_token"] = active.RefreshToken, ["resource"] = Resource
            }, cancellationToken);
            var refreshed = RegistrationFromToken(token.RootElement, active.ClientId, active.Subject, active.Email, active, _clock.GetUtcNow());
            _vault = _vault with { Registrations = _vault.Registrations.Select(x => x.ClientId == active.ClientId ? refreshed : x).ToList() };
            SaveVault();
            if (!refreshed.Scopes.Contains(RequiredScope, StringComparer.Ordinal))
                throw Failure("ChatGPT plan usage permission is no longer present. Connect again before continuing.", 403);
            _lastError = null;
            return refreshed.AccessToken!;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Resource + "/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(cancellationToken));
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) throw await ResponsesChatClient.ReadErrorAsync(response, cancellationToken);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!json.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            throw new ProviderException("ChatGPT returned an unexpected model catalog. Refresh the connection before continuing.");
        return models.EnumerateArray()
            .Where(x => x.TryGetProperty("visibility", out var visibility) && visibility.GetString() == "list")
            .Select(x => new ProviderModel(GetRequired(x, "slug"), x.TryGetProperty("display_name", out var display) ? display.GetString()! : GetRequired(x, "slug")))
            .ToList();
    }

    public async Task<string> SignOutAsync(CancellationToken cancellationToken)
    {
        // Stop in-flight inference using this connection before clearing or revoking its tokens.
        _sessionLifetime.Cancel();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var registration = ActiveRegistration;
            var remoteRevoked = registration?.RefreshToken is null;
            if (registration?.RefreshToken is not null)
            {
                try
                {
                    var discovery = await _oidc.GetConfigurationAsync(cancellationToken);
                    // Discovery is pinned to OpenAI; do not send a refresh token to an unrelated host.
                    var revocation = discovery.RevocationEndpoint;
                    if (Uri.TryCreate(revocation, UriKind.Absolute, out var endpoint) &&
                        endpoint.Scheme == "https" && endpoint.Host == "auth.openai.com")
                    {
                        using var response = await _http.PostAsync(endpoint, new FormUrlEncodedContent(new Dictionary<string, string>
                        {
                            ["token"] = registration.RefreshToken, ["token_type_hint"] = "refresh_token",
                            ["client_id"] = registration.ClientId
                        }), cancellationToken);
                        remoteRevoked = response.IsSuccessStatusCode;
                    }
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or InvalidOperationException)
                { remoteRevoked = false; }
            }
            if (registration is not null)
            {
                var cleared = registration with { AccessToken = null, RefreshToken = null, IdToken = null, Scopes = [], ExpiresAt = DateTimeOffset.MinValue };
                _vault = _vault with { Registrations = _vault.Registrations.Select(x => x.ClientId == registration.ClientId ? cleared : x).ToList() };
                SaveVault();
            }
            _attempts.Clear();
            _lastError = remoteRevoked ? null : "Signed out locally. Remote session revocation could not be confirmed; disconnect Research Atlas in ChatGPT Settings.";
            return _lastError ?? "Signed out. The local tokens were cleared and the renewable session ended.";
        }
        finally { _gate.Release(); }
    }

    private async Task<JsonDocument> PostTokenAsync(Dictionary<string, string> fields, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(fields), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Token response bodies and codes are deliberately not copied into logs/UI.
            throw Failure(response.StatusCode == System.Net.HttpStatusCode.BadRequest
                ? "The ChatGPT authorization or renewable session is no longer valid. Connect again."
                : "ChatGPT could not complete authorization right now. Try connecting again later.", 401);
        }
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private static SavedRegistration RegistrationFromToken(JsonElement token, string clientId, string subject,
        string? email, SavedRegistration? previous, DateTimeOffset now)
    {
        var access = GetRequired(token, "access_token");
        var tokenType = GetRequired(token, "token_type");
        if (!string.Equals(tokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new ProviderException("ChatGPT returned an unsupported token type.", 401);
        var scopes = token.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String
            ? scope.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            : previous?.Scopes ?? [];
        var ttl = token.TryGetProperty("expires_in", out var expiry) && expiry.TryGetInt32(out var seconds) ? seconds : 3600;
        if (ttl <= 0 || ttl > 86400) throw new ProviderException("ChatGPT returned an invalid token lifetime.", 401);
        return new(clientId, subject, email, access,
            token.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : previous?.RefreshToken,
            token.TryGetProperty("id_token", out var identity) ? identity.GetString() : previous?.IdToken,
            scopes, now.AddSeconds(ttl));
    }

    private void SaveVault() => ProviderSettings.WritePrivate(_vaultPath, _protector.Protect(JsonSerializer.Serialize(_vault)));
    private ProviderException Failure(string message, int status) { _lastError = message; return new(message, status); }
    internal static string GetRequired(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw new ProviderException($"OpenAI returned an invalid {name} field.");
    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static void ValidateLocalUrls(string callback, string ui)
    {
        if (!Uri.TryCreate(callback, UriKind.Absolute, out var callbackUri) || callbackUri.Scheme != "http" ||
            callbackUri.Host != "127.0.0.1" || callbackUri.AbsolutePath != "/auth/callback" ||
            !string.IsNullOrEmpty(callbackUri.Query) || !string.IsNullOrEmpty(callbackUri.Fragment))
            throw new InvalidOperationException("ChatGPT:CallbackUrl must be http://127.0.0.1:<port>/auth/callback for the supported local OAuth flow.");
        if (!Uri.TryCreate(ui, UriKind.Absolute, out var uiUri) || !uiUri.IsLoopback || uiUri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("ChatGPT:UiUrl must be a loopback HTTP(S) UI address in V0.");
    }
}
