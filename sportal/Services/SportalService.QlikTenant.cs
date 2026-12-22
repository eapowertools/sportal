using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using sportal.Data;

namespace sportal.Services
{
	// Sets up and tears down the Qlik Cloud side of a tenant, using the tenant's API key:
	// a web integration (so the browser can call /login/jwt-session from Sportal's origin)
	// and a JWT identity provider (so Qlik trusts tokens signed with the tenant's certificate).
	// Both are tagged with the certificate's public key thumbprint, which is how they're found again on delete.
	public partial class SportalService
	{
		// Redirects are followed by SendQlikRequestAsync instead: HttpClient drops the Authorization header
		// when it follows one itself, and Qlik redirects some calls (e.g. /api/v1/users/me to /api/v1/users/{id}).
		private static readonly HttpClient _qlikHttpClient = new HttpClient(new HttpClientHandler() { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

		// Used only by AddUserAsync's server-side sign-in. Cookies are turned off so the Qlik session that sign-in
		// starts is never stored or sent anywhere: the sign-in is only there to make Qlik create the user.
		private static readonly HttpClient _qlikSignInHttpClient = new HttpClient(new HttpClientHandler() { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(60) };

		private const int MAX_QLIK_REDIRECTS = 5;

		// Web integrations have no description field, so the thumbprint goes in the name instead.
		private const string WEB_INTEGRATION_NAME_PREFIX = "Sportal ";

		private const string IDP_DESCRIPTION_PREFIX = "Sportal JWT ";

		// Qlik's own built-in groups. Every user is in them, they aren't real groups, and sending one
		// in a sign-in token's "groups" claim makes Qlik fail with "Failed to create user groups" (BULK-01).
		private static readonly HashSet<string> IGNORED_QLIK_GROUPS = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"com.qlik.Everyone"
		};

		// Users whose subject starts with one of these are Qlik's own service accounts (bots), not people to sign in as,
		// so they're left out of the users list.
		private static readonly string[] IGNORED_QLIK_SUBJECT_PREFIXES =
		{
			"qlikbot\\"
		};

		// True if the subject is one of Qlik's bot accounts (see IGNORED_QLIK_SUBJECT_PREFIXES). These aren't listed, and
		// can't be added.
		internal static bool IsQlikBotSubject(string subject) =>
			IGNORED_QLIK_SUBJECT_PREFIXES.Any(prefix => (subject ?? "").TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

		// Users whose subject starts with this are taken to be ones Sportal added (its subjects look like "sportal\name"),
		// so they can be deleted from Sportal, even after a restart.
		private const string SPORTAL_SUBJECT_PREFIX = "sportal";

		// Users added by AddUserAsync since Sportal started, as SportalCreatedKey(hostname, subject). These count as
		// Sportal-created whatever their subject. Not saved, so after a restart only SPORTAL_SUBJECT_PREFIX applies.
		// Only read or changed while holding _tenantsLock.
		private readonly HashSet<string> _sportalCreatedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		private static string SportalCreatedKey(string hostname, string subject) => hostname + "\n" + subject;

		private bool IsSportalCreatedUser(string hostname, string subject)
		{
			if (subject.StartsWith(SPORTAL_SUBJECT_PREFIX, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			lock (_tenantsLock)
			{
				return _sportalCreatedUsers.Contains(SportalCreatedKey(hostname, subject));
			}
		}

		// Creates the web integration and JWT IdP in the Qlik tenant, and stores
		// WebIntegrationID, Issuer and KeyID on the tenant. If any step fails,
		// anything already created is removed again before the error is rethrown.
		private async Task SetupQlikTenantAsync(TenantData tenant, string sportalOrigin)
		{
			// Nothing has been created yet, so a bad key or hostname fails here with nothing to clean up.
			await ValidateApiKeyAsync(tenant);

			string thumbprint = tenant.GetPublicKeyThumbprint();
			try
			{
				JObject webIntegration = await CreateWebIntegrationAsync(tenant, thumbprint, sportalOrigin);
				tenant.WebIntegrationID = webIntegration["id"].ToString();
				string tenantId = webIntegration["tenantId"]?.ToString();

				// The thumbprint is 64 hex characters; the first 32 keep issuer and key ID unique per certificate.
				tenant.Issuer = "sportal-" + thumbprint.Substring(0, 32).ToLower();
				tenant.KeyID = thumbprint.Substring(0, 32).ToLower();

				await CreateJWTIdentityProviderAsync(tenant, thumbprint, tenantId);
			}
			catch
			{
				try
				{
					await DeleteQlikTenantAsync(tenant);
				}
				catch (Exception cleanupException)
				{
					Console.WriteLine("Failed to clean up '" + tenant.Hostname + "' after a failed setup: " + cleanupException.Message);
				}
				throw;
			}
		}

		// Works out why a sign-in to the tenant might have failed, by checking what Sportal can see with the
		// tenant's API key: the clock against Qlik's, the web integration's allowed origins, and the JWT IdP
		// that the token points at. Returns one plain-English line per problem found (empty if none), and
		// writes the full details, including the decoded token (not its signature), to the console.
		internal async Task<List<string>> DiagnoseSignInAsync(string tenantHostname, string pageOrigin, string jwtToken)
		{
			List<string> problems = new List<string>();
			TenantData tenant = _tenants.GetTenant(tenantHostname);
			if (tenant == null)
			{
				problems.Add("'" + tenantHostname + "' is no longer in Sportal's tenant list.");
				return problems;
			}

			Console.WriteLine("---- Sign-in diagnosis for '" + tenant.Hostname + "' ----");
			Console.WriteLine("Page origin: " + pageOrigin + ", web integration: " + tenant.WebIntegrationID + ", issuer: " + tenant.Issuer + ", key ID: " + tenant.KeyID);
			Console.WriteLine("Sportal clock (UTC): " + DateTime.UtcNow.ToString("o") + ", time zone: " + TimeZoneInfo.Local.Id);

			// 1. The token.
			JwtSecurityToken token = null;
			try
			{
				token = new JwtSecurityTokenHandler().ReadJwtToken(jwtToken);
				Console.WriteLine("Token header: " + token.Header.SerializeToJson());
				Console.WriteLine("Token payload: " + token.Payload.SerializeToJson());
			}
			catch (Exception e)
			{
				problems.Add("Sportal couldn't read the token it made: " + e.Message);
			}

			// 2. The clock. Every Qlik response carries its own time in the Date header.
			try
			{
				using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, "https://" + tenant.Hostname + "/api/v1/users/me");
				request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenant.ApiKey);
				DateTime sent = DateTime.UtcNow;
				using HttpResponseMessage response = await _qlikHttpClient.SendAsync(request);
				DateTime received = DateTime.UtcNow;
				if (response.Headers.Date.HasValue)
				{
					DateTime qlikTime = response.Headers.Date.Value.UtcDateTime;
					DateTime sportalTime = sent + TimeSpan.FromTicks((received - sent).Ticks / 2);
					double skewSeconds = (sportalTime - qlikTime).TotalSeconds;
					Console.WriteLine("Qlik clock (UTC): " + qlikTime.ToString("o") + ", Sportal is " + skewSeconds.ToString("+0;-0") + "s off");
					// The Date header only has whole seconds, so a few seconds of difference is noise.
					if (Math.Abs(skewSeconds) > 30)
					{
						problems.Add("This computer's clock is " + FormatDuration(Math.Abs(skewSeconds)) + (skewSeconds > 0 ? " ahead of" : " behind") + " Qlik's. Sign-in tokens are only valid for 3 minutes either side of now, so fix the clock (on Windows: Settings > Time & language > Date & time > Sync now).");
					}
				}
				if (token != null && response.Headers.Date.HasValue)
				{
					DateTime qlikTime = response.Headers.Date.Value.UtcDateTime;
					if (token.ValidFrom > qlikTime || token.ValidTo < qlikTime)
					{
						problems.Add("By Qlik's clock the token wasn't valid: it ran from " + token.ValidFrom.ToString("HH:mm:ss") + " to " + token.ValidTo.ToString("HH:mm:ss") + " UTC, and Qlik's time was " + qlikTime.ToString("HH:mm:ss") + " UTC.");
					}
				}
			}
			catch (Exception e)
			{
				Console.WriteLine("Couldn't read Qlik's clock: " + e.Message);
			}

			// 3. The web integration: it must exist and allow the address this page was opened from.
			try
			{
				JObject webIntegration = await SendQlikRequestAsync(tenant, HttpMethod.Get, "/api/v1/web-integrations/" + tenant.WebIntegrationID);
				string[] validOrigins = webIntegration?["validOrigins"]?.ToObject<string[]>() ?? new string[0];
				Console.WriteLine("Web integration " + tenant.WebIntegrationID + " allows: " + string.Join(", ", validOrigins));
				bool allowed = false;
				foreach (string origin in validOrigins)
				{
					if (string.Equals(origin.TrimEnd('/'), pageOrigin, StringComparison.OrdinalIgnoreCase))
					{
						allowed = true;
					}
				}
				if (!allowed)
				{
					problems.Add("This page is open at " + pageOrigin + ", but the tenant's web integration only allows " + (validOrigins.Length == 0 ? "no origins" : string.Join(", ", validOrigins)) + ". Open Sportal at an allowed address, or add " + pageOrigin + " to web integration " + tenant.WebIntegrationID + " in the Qlik management console.");
				}
			}
			catch (QlikApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
			{
				problems.Add("The tenant's web integration (" + tenant.WebIntegrationID + ") no longer exists in Qlik. Delete the tenant in Sportal's Settings and add it again.");
			}
			catch (Exception e)
			{
				Console.WriteLine("Couldn't check the web integration: " + e.Message);
			}

			// 4. The JWT IdP: one must match this Sportal's certificate, issuer and key ID.
			try
			{
				string thumbprint = tenant.GetPublicKeyThumbprint();
				List<JObject> identityProviders = await GetAllAsync(tenant, "/api/v1/identity-providers?limit=100");
				List<JObject> jwtIdentityProviders = new List<JObject>();
				foreach (JObject identityProvider in identityProviders)
				{
					if (identityProvider["protocol"]?.ToString() == "jwtAuth")
					{
						jwtIdentityProviders.Add(identityProvider);
						Console.WriteLine("JWT IdP " + identityProvider["id"] + ": active=" + identityProvider["active"] + ", issuer=" + identityProvider["options"]?["issuer"] + ", kid=" + identityProvider["options"]?["staticKeys"]?[0]?["kid"] + ", description=" + identityProvider["description"]);
					}
				}

				JObject ours = null;
				foreach (JObject identityProvider in jwtIdentityProviders)
				{
					if ((identityProvider["description"]?.ToString() ?? "").Contains(thumbprint, StringComparison.OrdinalIgnoreCase))
					{
						ours = identityProvider;
					}
				}

				if (ours == null)
				{
					problems.Add("The tenant has no JWT identity provider for this Sportal's certificate (" + jwtIdentityProviders.Count + " other JWT IdPs found). If this tenant was added from a different Sportal install, or its IdP was deleted in Qlik, delete the tenant here and add it again.");
				}
				else
				{
					if (ours["active"]?.Type == JTokenType.Boolean && !(bool)ours["active"])
					{
						problems.Add("The tenant's JWT identity provider for Sportal is turned off. Turn it on in the Qlik management console.");
					}
					if (ours["options"]?["issuer"]?.ToString() != tenant.Issuer)
					{
						problems.Add("The JWT identity provider's issuer (" + ours["options"]?["issuer"] + ") doesn't match the token's (" + tenant.Issuer + ").");
					}
					string idpKeyId = ours["options"]?["staticKeys"]?[0]?["kid"]?.ToString();
					if (idpKeyId != null && idpKeyId != tenant.KeyID)
					{
						problems.Add("The JWT identity provider's key ID (" + idpKeyId + ") doesn't match the token's (" + tenant.KeyID + ").");
					}
				}
			}
			catch (Exception e)
			{
				Console.WriteLine("Couldn't check the JWT identity providers: " + e.Message);
			}

			foreach (string problem in problems)
			{
				Console.WriteLine("Problem: " + problem);
			}
			Console.WriteLine(problems.Count == 0 ? "No problems found that Sportal can check." : "");
			Console.WriteLine("---- End of sign-in diagnosis ----");
			return problems;
		}

		private static string FormatDuration(double seconds)
		{
			TimeSpan duration = TimeSpan.FromSeconds(seconds);
			if (duration.TotalHours >= 1)
			{
				return (int)duration.TotalHours + "h " + duration.Minutes + "m";
			}
			if (duration.TotalMinutes >= 1)
			{
				return (int)duration.TotalMinutes + "m " + duration.Seconds + "s";
			}
			return duration.Seconds + "s";
		}

		// Fetches every user in the Qlik tenant (all pages of /api/v1/users), with the names of their assigned groups
		// (apart from Qlik's built-in ones, see IGNORED_QLIK_GROUPS). Qlik's bot accounts are skipped (see IGNORED_QLIK_SUBJECT_PREFIXES).
		// Qlik has no title or biography for a user, so those are left empty. A user whose subject matches a persona in
		// UserService gets that persona's picture.
		private async Task<User[]> FetchQlikUsersAsync(TenantData tenant)
		{
			List<JObject> qlikUsers = await GetAllAsync(tenant, "/api/v1/users?limit=100");
			List<User> users = new List<User>();
			foreach (JObject qlikUser in qlikUsers)
			{
				string subject = qlikUser["subject"]?.ToString() ?? "";
				if (IsQlikBotSubject(subject))
				{
					continue;
				}

				List<string> groups = new List<string>();
				if (qlikUser["assignedGroups"] is JArray assignedGroups)
				{
					foreach (JToken group in assignedGroups)
					{
						string groupName = group["name"]?.ToString();
						if (!string.IsNullOrEmpty(groupName) && !IGNORED_QLIK_GROUPS.Contains(groupName))
						{
							groups.Add(groupName);
						}
					}
				}

				// A built-in persona with the same subject lends the user their picture.
				users.Add(new User(
					subject,
					qlikUser["name"]?.ToString() ?? "",
					qlikUser["email"]?.ToString() ?? "",
					"",
					"",
					_userService?.GetPictureForSubject(subject) ?? "",
					"",
					groups.ToArray(),
					qlikUser["id"]?.ToString(),
					IsSportalCreatedUser(tenant.Hostname, subject)));
			}
			return users.ToArray();
		}

		// Adds a user to the tenant by signing them in once from here, the server, with a JWT made for them. Qlik creates a
		// user the first time they sign in, with the name, email and groups in the token, which the users API can't do (it
		// has no way to set groups). The session cookie Qlik sends back is thrown away. The tenant's users are then fetched
		// again so the new user shows up in the list. Throws with a message fit to show if anything is wrong.
		internal async Task<User> AddUserAsync(string tenantHostname, string name, string email, string subject, IEnumerable<string> groups)
		{
			TenantData tenant = _tenants.GetTenant(tenantHostname)
				?? throw new InvalidOperationException($"No tenant named '{tenantHostname}' has been added.");
			if (string.IsNullOrEmpty(tenant.Issuer) || string.IsNullOrEmpty(tenant.KeyID))
			{
				throw new InvalidOperationException($"'{tenant.Hostname}' isn't set up for sign-in. Delete it in Settings and add it again.");
			}

			name = name?.Trim() ?? "";
			email = email?.Trim() ?? "";
			subject = subject?.Trim() ?? "";
			if (name.Length == 0 || email.Length == 0 || subject.Length == 0)
			{
				throw new InvalidOperationException("Enter a name, an email and a subject.");
			}
			if (IsQlikBotSubject(subject))
			{
				throw new InvalidOperationException($"Subjects starting with '{IGNORED_QLIK_SUBJECT_PREFIXES[0]}' are for Qlik's bot accounts. Choose another subject.");
			}

			// Qlik's built-in groups can't go in the token (see IGNORED_QLIK_GROUPS).
			string[] groupNames = (groups ?? new string[0])
				.Select(g => g?.Trim())
				.Where(g => !string.IsNullOrEmpty(g) && !IGNORED_QLIK_GROUPS.Contains(g))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray();

			// A built-in persona's picture is only the thumbnail shown while Qlik doesn't list the user yet; it isn't in the token.
			User user = new User(subject, name, email, "", "", _userService?.GetPictureForSubject(subject) ?? "", "", groupNames, null, true);
			string jwtToken = GenerateToken(tenant, user);

			// No Origin header and no web integration: those are only needed when a browser makes this call.
			using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "https://" + tenant.Hostname + "/login/jwt-session"))
			{
				request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtToken);
				request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
				using HttpResponseMessage response = await _qlikSignInHttpClient.SendAsync(request);
				if (!response.IsSuccessStatusCode)
				{
					string responseText = await response.Content.ReadAsStringAsync();
					Console.WriteLine("Adding " + subject + " to '" + tenant.Hostname + "' failed: /login/jwt-session answered " + (int)response.StatusCode + " " + response.ReasonPhrase + ": " + responseText);
					throw new QlikApiException(response.StatusCode, "Qlik didn't accept the sign-in that creates the user: " + (int)response.StatusCode + " " + response.ReasonPhrase + GetQlikErrorDetail(responseText) + ".");
				}
			}
			Console.WriteLine("Added " + subject + " to '" + tenant.Hostname + "' with " + groupNames.Length + " groups.");
			lock (_tenantsLock)
			{
				_sportalCreatedUsers.Add(SportalCreatedKey(tenant.Hostname, subject));
			}

			// Fetch the users again so the list shows the user as Qlik has them. If that fails, or Qlik doesn't list them
			// yet, they're added to the list as they were sent, so they can be signed in as straight away.
			await LoadTenantUsersAsync(tenant);
			User[] users = tenant.Users ?? new User[0];
			User added = users.FirstOrDefault(u => string.Equals(u.Subject, subject, StringComparison.OrdinalIgnoreCase));
			if (added == null)
			{
				added = user;
				tenant.Users = users.Append(user).ToArray();
				tenant.UsersError = null;
				OnTenantsChanged();
			}
			return added;
		}

		// Deletes a Sportal-created user (see User.IsSportalCreated) from the Qlik tenant with the tenant's API key, and takes
		// them off the tenant's users list. A user Qlik no longer has counts as deleted. Throws with a message fit to show.
		internal async Task DeleteUserAsync(string tenantHostname, string subject)
		{
			TenantData tenant = _tenants.GetTenant(tenantHostname)
				?? throw new InvalidOperationException($"No tenant named '{tenantHostname}' has been added.");
			User user = (tenant.Users ?? new User[0]).FirstOrDefault(u => string.Equals(u.Subject, subject, StringComparison.Ordinal))
				?? throw new InvalidOperationException($"{tenant.Hostname} has no user with the subject '{subject}'.");
			if (!user.IsSportalCreated)
			{
				throw new InvalidOperationException($"{user.DisplayName} wasn't added by Sportal, so Sportal won't delete them.");
			}

			// A user added moments ago may have been listed before Qlik had them, without an ID: look again.
			string qlikId = user.QlikId;
			if (string.IsNullOrEmpty(qlikId))
			{
				await LoadTenantUsersAsync(tenant);
				qlikId = (tenant.Users ?? new User[0]).FirstOrDefault(u => string.Equals(u.Subject, subject, StringComparison.Ordinal))?.QlikId;
				if (string.IsNullOrEmpty(qlikId))
				{
					throw new InvalidOperationException($"Qlik doesn't list {user.DisplayName} yet, so they can't be deleted. Try again in a minute.");
				}
			}

			try
			{
				await SendQlikRequestAsync(tenant, HttpMethod.Delete, "/api/v1/users/" + Uri.EscapeDataString(qlikId));
				Console.WriteLine("Deleted " + subject + " (" + qlikId + ") from '" + tenant.Hostname + "'.");
			}
			catch (QlikApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
			{
				Console.WriteLine(subject + " (" + qlikId + ") was already gone from '" + tenant.Hostname + "'.");
			}

			lock (_tenantsLock)
			{
				_sportalCreatedUsers.Remove(SportalCreatedKey(tenant.Hostname, subject));
			}
			tenant.Users = (tenant.Users ?? new User[0]).Where(u => !string.Equals(u.Subject, subject, StringComparison.Ordinal)).ToArray();
			OnTenantsChanged();
		}

		// Checks the API key against the tenant before anything is created: the key must be accepted,
		// and its user must be a TenantAdmin, because creating the JWT identity provider requires it.
		private async Task ValidateApiKeyAsync(TenantData tenant)
		{
			JObject me;
			try
			{
				me = await SendQlikRequestAsync(tenant, HttpMethod.Get, "/api/v1/users/me");
			}
			catch (QlikApiException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
			{
				Console.WriteLine("API key check for '" + tenant.Hostname + "' failed: " + e.Message + ". " + DescribeApiKey(tenant.ApiKey));
				throw new InvalidOperationException("Qlik rejected the API key for '" + tenant.Hostname + "' (401 Unauthorized). " + DescribeApiKey(tenant.ApiKey), e);
			}
			catch (QlikApiException e) when (e.StatusCode == HttpStatusCode.Forbidden)
			{
				Console.WriteLine("API key check for '" + tenant.Hostname + "' failed: " + e.Message + ". " + DescribeApiKey(tenant.ApiKey));
				throw new InvalidOperationException("Qlik accepted the API key but refused the request on '" + tenant.Hostname + "': " + e.Message, e);
			}
			catch (QlikApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
			{
				throw new InvalidOperationException("'" + tenant.Hostname + "' doesn't look like a Qlik Cloud tenant. Check the hostname.", e);
			}
			catch (HttpRequestException e)
			{
				throw new InvalidOperationException("Couldn't reach '" + tenant.Hostname + "'. Check the hostname and your network connection.", e);
			}
			catch (TaskCanceledException e)
			{
				throw new InvalidOperationException("'" + tenant.Hostname + "' didn't respond in time. Try again.", e);
			}

			if (me?["id"] == null)
			{
				throw new InvalidOperationException("'" + tenant.Hostname + "' didn't return the API key's user. Check the hostname.");
			}

			// Roles given to the user directly. Newer tenants list them in "assignedRoles" ([{ "name": "TenantAdmin", ... }]),
			// older ones in "roles" (["TenantAdmin", ...]); "inferredRoles" (["TenantAdmin", ...]) includes roles from groups.
			List<string> roles = new List<string>();
			AddRoleNames(roles, me["assignedRoles"]);
			AddRoleNames(roles, me["roles"]);
			AddRoleNames(roles, me["inferredRoles"]);
			if (roles.Contains("TenantAdmin"))
			{
				return;
			}

			// The user can also be a Tenant Admin through a group, so check the roles of each of the user's groups.
			// /users/me may list a group's roles with it; if not, look the group up.
			bool groupRolesUnknown = false;
			if (me["assignedGroups"] is JArray assignedGroups)
			{
				foreach (JToken group in assignedGroups)
				{
					if (group["assignedRoles"] is JArray)
					{
						AddRoleNames(roles, group["assignedRoles"]);
					}
					else if (group["id"] != null)
					{
						try
						{
							JObject fullGroup = await SendQlikRequestAsync(tenant, HttpMethod.Get, "/api/v1/groups/" + Uri.EscapeDataString(group["id"].ToString()));
							AddRoleNames(roles, fullGroup?["assignedRoles"]);
						}
						catch (Exception e) when (e is QlikApiException || e is HttpRequestException || e is TaskCanceledException)
						{
							Console.WriteLine("Couldn't read the roles of group '" + group["name"] + "' on '" + tenant.Hostname + "': " + e.Message);
							groupRolesUnknown = true;
						}
					}
					if (roles.Contains("TenantAdmin"))
					{
						return;
					}
				}
			}

			// If no roles could be read at all, or a group's roles couldn't be, skip the check and let Qlik decide when the IdP is created.
			if (roles.Count > 0 && !groupRolesUnknown)
			{
				string userName = me["name"]?.ToString() ?? me["id"].ToString();
				throw new InvalidOperationException("The API key is valid, but its user (" + userName + ") isn't a Tenant Admin on '" + tenant.Hostname + "', directly or through a group. Sportal needs a Tenant Admin's API key to set up the tenant.");
			}
		}

		// Adds role names from either [{ "name": "TenantAdmin" }, ...] or ["TenantAdmin", ...].
		private static void AddRoleNames(List<string> roles, JToken roleList)
		{
			if (roleList is not JArray array)
			{
				return;
			}
			foreach (JToken role in array)
			{
				string name = role.Type == JTokenType.Object ? role["name"]?.ToString() : role.ToString();
				if (!string.IsNullOrEmpty(name))
				{
					roles.Add(name);
				}
			}
		}

		// Reads the API key locally (Qlik API keys are JWTs) to explain a rejected key. Never includes the key itself.
		private static string DescribeApiKey(string apiKey)
		{
			if (string.IsNullOrEmpty(apiKey))
			{
				return "The API key is empty.";
			}
			if (apiKey.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
			{
				return "The API key starts with 'Bearer '. Paste only the key itself.";
			}

			JwtSecurityToken token;
			try
			{
				token = new JwtSecurityTokenHandler().ReadJwtToken(apiKey);
			}
			catch
			{
				return "The API key doesn't look like a Qlik API key (" + apiKey.Length + " characters; a Qlik key is a long token with two dots in it). Check that the whole key was copied.";
			}

			List<string> facts = new List<string>();
			if (token.ValidTo != DateTime.MinValue)
			{
				facts.Add(token.ValidTo < DateTime.UtcNow
					? "it expired on " + token.ValidTo.ToString("yyyy-MM-dd HH:mm") + " UTC"
					: "it expires on " + token.ValidTo.ToString("yyyy-MM-dd HH:mm") + " UTC");
			}
			string keyTenantId = token.Claims.FirstOrDefault(c => c.Type == "tenantId")?.Value;
			if (!string.IsNullOrEmpty(keyTenantId))
			{
				facts.Add("it was issued for tenant ID " + keyTenantId);
			}
			if (!string.IsNullOrEmpty(token.Issuer))
			{
				facts.Add("its issuer is '" + token.Issuer + "'");
			}
			return facts.Count == 0
				? "The key is a well-formed token. Check that it hasn't been revoked."
				: "The key is a well-formed token: " + string.Join(", ", facts) + ". Check that it hasn't been revoked and that this is the tenant it was created on.";
		}

		// Deletes every web integration and JWT IdP in the Qlik tenant that carries this tenant's thumbprint.
		private async Task DeleteQlikTenantAsync(TenantData tenant)
		{
			string thumbprint = tenant.GetPublicKeyThumbprint();
			if (string.IsNullOrEmpty(thumbprint))
			{
				return;
			}

			List<JObject> identityProviders = await GetAllAsync(tenant, "/api/v1/identity-providers?limit=100");
			foreach (JObject identityProvider in identityProviders)
			{
				string description = identityProvider["description"]?.ToString() ?? "";
				if (identityProvider["protocol"]?.ToString() == "jwtAuth" && description.Contains(thumbprint, StringComparison.OrdinalIgnoreCase))
				{
					await SendQlikRequestAsync(tenant, HttpMethod.Delete, "/api/v1/identity-providers/" + identityProvider["id"]);
				}
			}

			List<JObject> webIntegrations = await GetAllAsync(tenant, "/api/v1/web-integrations?limit=100");
			foreach (JObject webIntegration in webIntegrations)
			{
				string name = webIntegration["name"]?.ToString() ?? "";
				if (name.Contains(thumbprint, StringComparison.OrdinalIgnoreCase))
				{
					await SendQlikRequestAsync(tenant, HttpMethod.Delete, "/api/v1/web-integrations/" + webIntegration["id"]);
				}
			}
		}

		private async Task<JObject> CreateWebIntegrationAsync(TenantData tenant, string thumbprint, string sportalOrigin)
		{
			JObject body = new JObject()
			{
				["name"] = WEB_INTEGRATION_NAME_PREFIX + thumbprint,
				["validOrigins"] = new JArray(sportalOrigin)
			};

			JObject webIntegration = await SendQlikRequestAsync(tenant, HttpMethod.Post, "/api/v1/web-integrations", body);
			if (webIntegration?["id"] == null)
			{
				throw new InvalidOperationException("Qlik didn't return an ID for the new web integration.");
			}
			return webIntegration;
		}

		private async Task CreateJWTIdentityProviderAsync(TenantData tenant, string thumbprint, string tenantId)
		{
			JObject body = new JObject()
			{
				["provider"] = "external",
				["protocol"] = "jwtAuth",
				["interactive"] = false,
				["active"] = true,
				["description"] = IDP_DESCRIPTION_PREFIX + thumbprint,
				["options"] = new JObject()
				{
					["issuer"] = tenant.Issuer,
					["staticKeys"] = new JArray(new JObject()
					{
						["kid"] = tenant.KeyID,
						["pem"] = tenant.X509.ExportCertificatePem()
					})
				}
			};
			if (!string.IsNullOrEmpty(tenantId))
			{
				body["tenantIds"] = new JArray(tenantId);
			}

			await SendQlikRequestAsync(tenant, HttpMethod.Post, "/api/v1/identity-providers", body);
		}

		// Follows links.next.href until every page of a Qlik list endpoint has been read.
		private async Task<List<JObject>> GetAllAsync(TenantData tenant, string path)
		{
			List<JObject> items = new List<JObject>();
			string nextPath = path;
			while (!string.IsNullOrEmpty(nextPath))
			{
				JObject page = await SendQlikRequestAsync(tenant, HttpMethod.Get, nextPath);
				if (page?["data"] is JArray data)
				{
					foreach (JToken item in data)
					{
						if (item is JObject itemObject)
						{
							items.Add(itemObject);
						}
					}
				}

				string nextHref = page?["links"]?["next"]?["href"]?.ToString();
				nextPath = string.IsNullOrEmpty(nextHref) || nextHref == nextPath ? null : nextHref;
			}
			return items;
		}

		// Calls the tenant's API with its API key. pathOrUrl is either a path ("/api/v1/...")
		// or a full URL on the tenant (as returned in links.next.href). Returns the JSON body, or null if empty.
		// Redirects are followed with the API key kept, but only while they stay on the tenant's host.
		private async Task<JObject> SendQlikRequestAsync(TenantData tenant, HttpMethod method, string pathOrUrl, JObject body = null)
		{
			Uri tenantUri = new Uri("https://" + tenant.Hostname);
			Uri requestUri = new Uri(tenantUri, pathOrUrl);

			for (int redirects = 0; ; redirects++)
			{
				if (!string.Equals(requestUri.Host, tenantUri.Host, StringComparison.OrdinalIgnoreCase) || requestUri.Scheme != Uri.UriSchemeHttps)
				{
					throw new InvalidOperationException("Refusing to send the API key to '" + requestUri.GetLeftPart(UriPartial.Authority) + "'.");
				}

				using HttpRequestMessage request = new HttpRequestMessage(method, requestUri);
				request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tenant.ApiKey);
				request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
				if (body != null)
				{
					request.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
				}

				using HttpResponseMessage response = await _qlikHttpClient.SendAsync(request);
				int statusCode = (int)response.StatusCode;
				if (statusCode >= 300 && statusCode < 400 && response.Headers.Location != null)
				{
					if (redirects >= MAX_QLIK_REDIRECTS)
					{
						throw new QlikApiException(response.StatusCode, method + " " + requestUri.AbsolutePath + " was redirected too many times.");
					}
					requestUri = new Uri(requestUri, response.Headers.Location);
					continue;
				}

				string responseText = await response.Content.ReadAsStringAsync();
				if (!response.IsSuccessStatusCode)
				{
					throw new QlikApiException(response.StatusCode, method + " " + requestUri.AbsolutePath + " failed with " + statusCode + " " + response.ReasonPhrase + GetQlikErrorDetail(responseText));
				}

				if (string.IsNullOrWhiteSpace(responseText))
				{
					return null;
				}
				return JObject.Parse(responseText);
			}
		}

		// Qlik errors look like { "errors": [ { "title": "...", "detail": "..." } ] }.
		private static string GetQlikErrorDetail(string responseText)
		{
			try
			{
				JToken error = JObject.Parse(responseText)["errors"]?[0];
				string detail = error?["detail"]?.ToString() ?? error?["title"]?.ToString();
				return string.IsNullOrEmpty(detail) ? "" : ": " + detail;
			}
			catch
			{
				return "";
			}
		}
	}

	// A Qlik API call that came back with an error status.
	internal class QlikApiException : InvalidOperationException
	{
		public HttpStatusCode StatusCode { get; }

		public QlikApiException(HttpStatusCode statusCode, string message) : base(message)
		{
			StatusCode = statusCode;
		}
	}
}
