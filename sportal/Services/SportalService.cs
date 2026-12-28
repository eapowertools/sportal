using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.IdentityModel.Tokens;
using sportal.Data;

namespace sportal.Services
{
	// Sportal's main service: tenants (adding, setup, deleting, saving), their certificates, and JWT login tokens.
	public partial class SportalService
	{
		private Tenants _tenants = null;

		private readonly object _tenantsLock = new object();

		// Hostnames with a delete in progress. Shared across all browser sessions;
		// only read or changed while holding _tenantsLock.
		private readonly HashSet<string> _deletingHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// Hostnames being set up by AddNewTenantAsync; not in _tenants until setup finishes.
		// Only read or changed while holding _tenantsLock.
		private readonly HashSet<string> _addingHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// Raised when a tenant is added or deleted, or a tenant's users finish loading (or fail to).
		// Raised on a background thread: Blazor components should handle it with InvokeAsync.
		public event Action TenantsChanged;

		private void OnTenantsChanged()
		{
			try
			{
				TenantsChanged?.Invoke();
			}
			catch (Exception e)
			{
				Console.WriteLine("A TenantsChanged handler failed: " + e.Message);
			}
		}

		// The built-in personas, used for their pictures.
		private readonly UserService _userService;

		public SportalService(UserService userService)
		{
			_userService = userService;
			Console.WriteLine("Looking for 'tenants.tdf' file in: " + SportalFolder.WorkingDirectory);
			//try to load tenant data file
			if (File.Exists(Path.Combine(SportalFolder.WorkingDirectory, "tenants.tdf")))
			{
				Stream openFileStream = File.OpenRead(Path.Combine(SportalFolder.WorkingDirectory, "tenants.tdf"));
				_tenants = (Tenants)JsonSerializer.Deserialize(openFileStream, typeof(Tenants));
				openFileStream.Close();

				// Users aren't saved in tenants.tdf, so fetch them again from Qlik. This runs in the
				// background so a slow or unreachable tenant doesn't hold up the page.
				foreach (TenantData tenant in _tenants.AllTenants)
				{
					_ = LoadTenantUsersAsync(tenant);
				}
			}
			else
			{
				_tenants = new Tenants();
				SaveTenantData();
			}
		}

		// Fetches the tenant's users from Qlik and stores them on the tenant. Never throws: if the fetch
		// fails, the error is logged, the tenant keeps whatever users it had, and false is returned.
		private async Task<bool> LoadTenantUsersAsync(TenantData tenant)
		{
			try
			{
				User[] users = await FetchQlikUsersAsync(tenant);
				tenant.Users = users;
				tenant.UsersError = null;
				Console.WriteLine("Loaded " + users.Length + " users from '" + tenant.Hostname + "'.");
				return true;
			}
			catch (Exception e)
			{
				tenant.UsersError = e.Message;
				Console.WriteLine("Failed to load users from '" + tenant.Hostname + "': " + e.Message);
				return false;
			}
			finally
			{
				OnTenantsChanged();
			}
		}

		private void SaveTenantData()
		{
			Stream SaveFileStream = File.Create(Path.Combine(SportalFolder.WorkingDirectory, "tenants.tdf"));
			JsonSerializer.Serialize(SaveFileStream, _tenants);
			SaveFileStream.Close();
		}

		private X509Certificate2 GenerateCertificate()
		{
			string CertificateName = "sportal.qlikcloud.com";
			SubjectAlternativeNameBuilder sanBuilder = new SubjectAlternativeNameBuilder();
			sanBuilder.AddDnsName("localhost");
			sanBuilder.AddDnsName("qlikcloud.com");

			X500DistinguishedName distinguishedName = new X500DistinguishedName($"CN={CertificateName}");

			using (RSA rsa = RSA.Create(2048))
			{
				var request = new CertificateRequest(distinguishedName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

				request.CertificateExtensions.Add(
					new X509KeyUsageExtension(X509KeyUsageFlags.DataEncipherment | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DigitalSignature, false));


				request.CertificateExtensions.Add(
				   new X509EnhancedKeyUsageExtension(
					   new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

				request.CertificateExtensions.Add(sanBuilder.Build());

				X509Certificate2 certificate = request.CreateSelfSigned(new DateTimeOffset(DateTime.UtcNow.AddDays(-1)), new DateTimeOffset(DateTime.UtcNow.AddDays(825)));

				return certificate;
			}
		}

		// public Task<string> GetPublicKey(string tenantHost)
		// {
		// 	TenantData td = _tenants.GetTenant(tenantHost);
		// 	return Task.FromResult(td.);
		// }

		public string GenerateToken(TenantData td, User user)
		{
			var tokenHandler = new JwtSecurityTokenHandler();
			RsaSecurityKey securityKey = new RsaSecurityKey(td.X509.GetRSAPrivateKey());
			securityKey.KeyId = td.KeyID;
			var signingCredentials = new SigningCredentials(securityKey, SecurityAlgorithms.RsaSha256);

			var tokenDescriptor = new SecurityTokenDescriptor
			{
				Subject = new ClaimsIdentity(new Claim[]
				{
					new Claim("jti", Guid.NewGuid().ToString()),
					new Claim("sub", user.Subject),
					new Claim("subType", "user"),
					new Claim("name", user.DisplayName),
					new Claim("email", user.Email),
					new Claim("email_verified", "true", ClaimValueTypes.Boolean)
				}),
				Expires = DateTime.Now.AddMinutes(3),
				Issuer = td.Issuer,
				Audience = "qlik.api/login/jwt-session",
				NotBefore = DateTime.Now.AddMinutes(-3),
				SigningCredentials = signingCredentials
			};
			if (user.HasImageURL())
			{
				tokenDescriptor.Subject.AddClaim(new Claim("picture", user.ImageURL));
			}
			// Added as a string array so "groups" is always a JSON array, even with one group
			// (separate "groups" claims collapse to a plain string when there's only one).
			if (user.Groups.Length > 0)
			{
				tokenDescriptor.Claims = new Dictionary<string, object>() { ["groups"] = user.Groups };
			}

			var token = tokenHandler.CreateToken(tokenDescriptor);
			string jwtToken = tokenHandler.WriteToken(token);
			return jwtToken;
		}

		public async Task<LoginObject> GetLoginObjectAsync(string tenantHostname, User u)
		{
			TenantData td = _tenants.GetTenant(tenantHostname)
				?? throw new InvalidOperationException($"No tenant named '{tenantHostname}' has been added.");
			if (string.IsNullOrEmpty(td.WebIntegrationID) || string.IsNullOrEmpty(td.Issuer) || string.IsNullOrEmpty(td.KeyID))
			{
				throw new InvalidOperationException($"'{td.Hostname}' isn't set up for sign-in. Delete it in Settings and add it again.");
			}
			Task<LoginObject> loginObjectTask = new Task<LoginObject>(() =>
			{
				LoginObject loginObject = new LoginObject() { Hostname = td.Hostname, WebIntegrationID = td.WebIntegrationID };
				loginObject.JWTToken = GenerateToken(td, u);
				return loginObject;
			});
			loginObjectTask.Start();

			return await loginObjectTask;
		}

		public Task<TenantData[]> GetTenantDataAsync()
		{
			return Task.FromResult(_tenants.AllTenants);
		}

		public Stream GetCertificateFilestream(string tenantHostname)
		{
			TenantData td = _tenants.GetTenant(tenantHostname)
				?? throw new InvalidOperationException($"No tenant named '{tenantHostname}' has been added.");
			byte[] certificateByteArray = td.X509.Export(X509ContentType.Pfx);
			var fileStream = new MemoryStream(certificateByteArray);
			return fileStream;
		}

		// <name>.<region>.qlikcloud.com, e.g. yourtenant.us.qlikcloud.com. The name is one DNS label
		// (letters, digits and hyphens, not starting or ending with a hyphen); the region is 2 letters or digits.
		private static readonly Regex _tenantHostnameRegex = new Regex(@"^[a-z0-9]([a-z0-9-]*[a-z0-9])?\.[a-z0-9]{2}\.qlikcloud\.com\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		internal const string TENANT_HOSTNAME_FORMAT = "<name>.<region>.qlikcloud.com, with a 2-character region (e.g. yourtenant.us.qlikcloud.com)";

		internal static bool IsValidTenantHostname(string hostname)
		{
			if (string.IsNullOrEmpty(hostname) || hostname.Length > 253)
			{
				return false;
			}
			return _tenantHostnameRegex.IsMatch(hostname);
		}

		internal async Task<TenantData> AddNewTenantAsync(string hostname, string apiKey, string sportalOrigin)
		{
			if (!IsValidTenantHostname(hostname))
			{
				throw new ArgumentException("The hostname must be " + TENANT_HOSTNAME_FORMAT + ".");
			}
			string normalizedHost = hostname.ToLower();
			if (string.IsNullOrWhiteSpace(apiKey))
			{
				throw new ArgumentException("An API key is required.");
			}

			TenantData newTenant;
			lock (_tenantsLock)
			{
				if (_deletingHosts.Contains(normalizedHost))
				{
					throw new InvalidOperationException($"'{normalizedHost}' is still being deleted. Try again once it's gone.");
				}
				if (_addingHosts.Contains(normalizedHost))
				{
					throw new InvalidOperationException($"'{normalizedHost}' is already being set up.");
				}
				if (_tenants.GetTenant(normalizedHost) != null)
				{
					throw new InvalidOperationException($"'{normalizedHost}' has already been added.");
				}
				// Reserve the hostname so nobody else can add it while it's being set up.
				_addingHosts.Add(normalizedHost);
			}

			try
			{
				using X509Certificate2 certificate = GenerateCertificate();
				newTenant = new TenantData()
				{
					Hostname = normalizedHost,
					ApiKey = apiKey.Trim(),
					Certificate = certificate.Export(X509ContentType.Pkcs12)
				};

				// Creates the web integration and JWT IdP in Qlik and fills in WebIntegrationID, Issuer and KeyID.
				// If this throws, the tenant is not added and can be added again.
				await SetupQlikTenantAsync(newTenant, sportalOrigin);

				// The tenant is set up, so it's added even if this fails; newTenant.Users is then left null.
				await LoadTenantUsersAsync(newTenant);

				lock (_tenantsLock)
				{
					_tenants.AddTenant(newTenant);
					SaveTenantData();
				}
				OnTenantsChanged();
			}
			finally
			{
				lock (_tenantsLock)
				{
					_addingHosts.Remove(normalizedHost);
				}
			}

			return newTenant;
		}

		internal async Task DeleteTenantAsync(string hostname)
		{
			TenantData tenant;
			lock (_tenantsLock)
			{
				tenant = _tenants.GetTenant(hostname)
					?? throw new InvalidOperationException($"No tenant named '{hostname}' has been added.");
				if (!_deletingHosts.Add(tenant.Hostname))
				{
					throw new InvalidOperationException($"'{tenant.Hostname}' is already being deleted.");
				}
			}

			try
			{
				// Removes the web integration and JWT IdP from Qlik.
				// If this throws, the tenant is kept and can be deleted again.
				await DeleteQlikTenantAsync(tenant);

				lock (_tenantsLock)
				{
					_tenants.DeleteTenant(tenant.Hostname);
					SaveTenantData();
				}
				OnTenantsChanged();
			}
			finally
			{
				lock (_tenantsLock)
				{
					_deletingHosts.Remove(tenant.Hostname);
				}
			}
		}

		// Moves the tenant to the given position in the list (0 is first) and saves the order, which the
		// tenant drop-down on the main page follows.
		internal void MoveTenant(string hostname, int toIndex)
		{
			lock (_tenantsLock)
			{
				if (!_tenants.MoveTenant(hostname, toIndex))
				{
					return;
				}
				SaveTenantData();
			}
			OnTenantsChanged();
		}

		internal bool IsDeleting(string hostname)
		{
			lock (_tenantsLock)
			{
				return _deletingHosts.Contains(hostname);
			}
		}
	}
}
