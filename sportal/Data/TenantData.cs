using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;

namespace sportal.Data
{
	[Serializable]
	public class TenantData
	{
		public string Hostname { get; set; }

		public string ApiKey { get; set; }

		public string WebIntegrationID { get; set; }

		public string Issuer { get; set; }

		public string KeyID { get; set; }

		public byte[] Certificate { get; set; }

		// The tenant's users, fetched from Qlik when the tenant is added and each time tenants.tdf is loaded.
		// Never written to JSON by either serializer in the project. Null until the first fetch succeeds.
		[System.Text.Json.Serialization.JsonIgnore]
		[Newtonsoft.Json.JsonIgnore]
		public User[] Users { get; set; }

		// Why the last user fetch failed, or null if it succeeded or hasn't finished. Not saved either.
		[System.Text.Json.Serialization.JsonIgnore]
		[Newtonsoft.Json.JsonIgnore]
		public string UsersError { get; set; }

		[NonSerialized]
		private X509Certificate2 _x509;

		[JsonIgnore]
		public X509Certificate2 X509 =>
			_x509 ??= Certificate is { Length: > 0 }
				? X509CertificateLoader.LoadPkcs12(this.Certificate, null, X509KeyStorageFlags.Exportable)
				: null;

		public string GetPublicKeyThumbprint()
		{
			if (Certificate is null || Certificate.Length == 0)
				return null;

			using var cert = X509CertificateLoader.LoadPkcs12(Certificate, null);
			byte[] spki = cert.PublicKey.ExportSubjectPublicKeyInfo();
			return Convert.ToHexString(SHA256.HashData(spki));
		}
	}
}
