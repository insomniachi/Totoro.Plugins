using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flurl;
using Flurl.Http;
using Microsoft.Extensions.Logging;
using Totoro.Core.Settings;
using Totoro.Plugins.Shared;

namespace Totoro.Plugins.Shikimori;

/// <summary>
/// Requests to Shikimori and the user's login. Logins last a day, so the token is refreshed (and saved) on first use
/// after it has expired. A singleton, so everything shares one login.
/// </summary>
internal sealed class ShikimoriSession(IModuleSettings<Settings> settings, ILogger<ShikimoriSession> logger)
{
	public const string Site = "https://shikimori.io";

	// The OAuth application's, from shikimori.io/oauth/applications, with Callback as its redirect URI. Shikimori bans
	// clients whose User-Agent doesn't name their application. The id and secret are baked in at build time (see the
	// csproj); a build without them signs in to nothing and says so, and the rest works signed out.
	public const string AppName = "Totoro";
	public static readonly string ClientId = BuildMetadata("ShikimoriClientId");
	public static readonly string ClientSecret = BuildMetadata("ShikimoriClientSecret");
	public static readonly Uri Callback = new("http://localhost:2222/callback");

	private static readonly JsonSerializerOptions s_graphQl = new(JsonSerializerDefaults.Web);
	private static readonly JsonSerializerOptions s_rest = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

	private readonly OAuthLogin<ShikimoriToken> _login = new(() => settings.Value.Auth, token =>
	{
		settings.Value.Auth = token;
		settings.Save();
	}, refreshToken => RequestTokenAsync(new
	{
		grant_type = "refresh_token",
		client_id = ClientId,
		client_secret = ClientSecret,
		refresh_token = refreshToken,
	}), logger, "Shikimori");

	private long? _userId;

	public bool IsSignedIn => settings.Value.Auth is not null;

	public bool IncludeNsfw => settings.Value.IncludeNsfw;

	public static bool IsRegistered => ClientId.Length > 0 && ClientSecret.Length > 0;

	private static string BuildMetadata(string key) =>
		typeof(ShikimoriSession).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value ?? "";

	/// <summary>
	/// Sends a request to <paramref name="path"/>, with the user's (current) token if they're signed in. If Shikimori
	/// turns the token down before it expires, it's refreshed and the request sent once more.
	/// </summary>
	private async Task<IFlurlResponse> SendAsync(string path, Func<IFlurlRequest, Task<IFlurlResponse>> send)
	{
		var token = await _login.GetAccessTokenAsync();
		try
		{
			return await send(Request(path, token));
		}
		catch (FlurlHttpException ex) when (ex.StatusCode == 401 && token is not null)
		{
			return await send(Request(path, await _login.GetAccessTokenAsync(rejected: token)));
		}
	}

	private static IFlurlRequest Request(string path, string? token)
	{
		var request = new Url(Site).AppendPathSegment(path).WithHeader("User-Agent", AppName);
		return token is null ? request : request.WithOAuthBearerToken(token);
	}

	/// <summary>Runs a GraphQL query and reads its <paramref name="field"/>. Throws if Shikimori reports an error.</summary>
	public async Task<T> QueryAsync<T>(string query, string field, CancellationToken ct = default)
	{
		var response = await (await SendAsync("api/graphql", x => x.PostJsonAsync(new { query }, cancellationToken: ct))).GetStringAsync();
		var json = JsonNode.Parse(response);
		if (json?["errors"] is JsonArray { Count: > 0 } errors)
		{
			throw new InvalidOperationException($"Shikimori: {errors[0]?["message"]}");
		}

		// Null too when signed out and asking for the current user.
		var data = json?["data"]?[field] ?? throw new InvalidOperationException($"Shikimori returned no {field}");
		return data.Deserialize<T>(s_graphQl)!;
	}

	/// <summary>Sends a list change to Shikimori's REST API (GraphQL can't change lists) and reads the entry it returns.</summary>
	/// <param name="rateId">The entry to change; null to add one.</param>
	public async Task<ShikiUserRate?> SendRateAsync(long? rateId, Func<IFlurlRequest, Task<IFlurlResponse>> send)
	{
		var json = await (await SendAsync(rateId is { } id ? $"api/v2/user_rates/{id}" : "api/v2/user_rates", send)).GetStringAsync();
		return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ShikiUserRate>(json, s_rest);
	}

	public async Task<long> GetUserIdAsync(CancellationToken ct = default)
	{
		return _userId ??= (await GetUserAsync(ct))?.Id ?? throw new InvalidOperationException("Not signed in to Shikimori");
	}

	public Task<ShikiUser?> GetUserAsync(CancellationToken ct = default)
	{
		return QueryAsync<ShikiUser?>("{ currentUser { id nickname avatarUrl } }", "currentUser", ct);
	}

	/// <summary>Finishes signing in with the code Shikimori's sign-in page redirected with.</summary>
	public async Task SignInAsync(string code)
	{
		await SetAuthAsync(await RequestTokenAsync(new
		{
			grant_type = "authorization_code",
			client_id = ClientId,
			client_secret = ClientSecret,
			code,
			redirect_uri = Callback.ToString(),
		}));
	}

	public Task SignOutAsync() => SetAuthAsync(null);

	private async Task SetAuthAsync(ShikimoriToken? token)
	{
		await _login.SetAsync(token);
		_userId = null;
	}

	private static Task<ShikimoriToken> RequestTokenAsync(object body) =>
		OAuthLogin<ShikimoriToken>.RequestAsync(new Url(Site).AppendPathSegments("oauth", "token").WithHeader("User-Agent", AppName), body,
												TimeSpan.FromDays(1), "Shikimori");
}
