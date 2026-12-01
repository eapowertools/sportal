using System;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.IdentityModel.Tokens;
using sportal.Data;

namespace sportal.Services
{
	public class JWTService
	{
		private Tenants _tenants = null;

		private X509Certificate2 _certificate;

		public JWTService(UserService userService)
		{
			Console.WriteLine("Looking for 'tenants.tdf' file in: " + SportalFolder.WorkingDirectory);
			//try to load tenant data file
			if (File.Exists(Path.Combine(SportalFolder.WorkingDirectory, "tenants.tdf")))
			{
				Stream openFileStream = File.OpenRead(Path.Combine(SportalFolder.WorkingDirectory, "tenants.tdf"));
				_tenants = (Tenants)JsonSerializer.Deserialize(openFileStream, typeof(Tenants));
				openFileStream.Close();
			}
			else
			{
				_tenants = new Tenants();
				SaveTenantData();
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
			RsaSecurityKey securityKey = new RsaSecurityKey(RSACertificateExtensions.GetRSAPrivateKey(_certificate));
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
			for (int i = 0; i < user.Groups.Length; i++)
			{
				tokenDescriptor.Subject.AddClaim(new Claim("groups", user.Groups[i]));
			}

			var token = tokenHandler.CreateToken(tokenDescriptor);
			string jwtToken = tokenHandler.WriteToken(token);
			return jwtToken;
		}

		public async Task<LoginObject> GetLoginObjectAsync(string tenantHostname, User u)
		{
			TenantData td = _tenants.GetTenant(tenantHostname);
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

		public void SaveUpdatedTenantData(string hostname, string webIntegrationID, string jwtIssuer, string jwtKeyID)
		{
			// Task<TenantData> saveTenantDataTask = new Task<TenantData>(() =>
			// {
			// 	// _tenantData.Hostname = hostname;
			// 	// _tenantData.WebIntegrationID = webIntegrationID;
			// 	// _tenantData.Issuer = jwtIssuer;
			// 	// _tenantData.KeyID = jwtKeyID;
			// 	SaveTenantData();
			// 	// return _tenantData;
			// });
			// saveTenantDataTask.Start();

			return;
		}

		public Stream GetCertificateFilestream()
		{
			byte[] certificateByteArray = _certificate.Export(X509ContentType.Pfx);
			var fileStream = new MemoryStream(certificateByteArray);
			return fileStream;
		}

		internal void AddNewTenant(string hostname, string apiKey)
		{
			throw new NotImplementedException();
		}
	}
}
