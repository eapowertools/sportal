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
			return this.AllTenants.FirstOrDefault(t => t.Hostname == hostname);
		}

		public void DeleteTenant(string hostname)
		{
			if (AllTenants.Length == 0)
			{
				return;
			}
			TenantData[] newTenants = new TenantData[AllTenants.Length - 1];
			int newTenantsCounter = 0;
			for (int i = 0; i < AllTenants.Length; i++)
			{
				if (AllTenants[i].Hostname != hostname)
				{
					newTenants[newTenantsCounter] = AllTenants[i];
					newTenantsCounter++;
				}
			}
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
