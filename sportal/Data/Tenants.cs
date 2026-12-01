using System;
using System.Linq;

namespace sportal.Data
{
	[Serializable]
	public class Tenants
	{
		public TenantData[] AllTenants { get; set; }

		public Tenants()
		{
			AllTenants = new TenantData[0];
		}

		public TenantData GetTenant(string hostname)
		{
			return this.AllTenants.FirstOrDefault(t => string.Equals(t.Hostname, hostname, StringComparison.OrdinalIgnoreCase));
		}

		public void DeleteTenant(string hostname)
		{
			this.AllTenants = this.AllTenants
				.Where(t => !string.Equals(t.Hostname, hostname, StringComparison.OrdinalIgnoreCase))
				.ToArray();
		}

		public void AddTenant(TenantData newTenant)
		{
			TenantData[] newTenants = new TenantData[AllTenants.Length + 1];
			for (int i = 0; i < AllTenants.Length; i++)
			{
				newTenants[i] = AllTenants[i];
			}
			newTenants[newTenants.Length - 1] = newTenant;

			this.AllTenants = newTenants;
		}
	}
}
