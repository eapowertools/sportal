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

		// Moves the tenant to the given position (0 is first). The order is the one saved, and shown everywhere.
		// Returns false if there's no such tenant or it's already there.
		public bool MoveTenant(string hostname, int toIndex)
		{
			int fromIndex = Array.FindIndex(this.AllTenants, t => string.Equals(t.Hostname, hostname, StringComparison.OrdinalIgnoreCase));
			toIndex = Math.Clamp(toIndex, 0, Math.Max(this.AllTenants.Length - 1, 0));
			if (fromIndex < 0 || fromIndex == toIndex)
			{
				return false;
			}
			var reordered = this.AllTenants.ToList();
			TenantData moved = reordered[fromIndex];
			reordered.RemoveAt(fromIndex);
			reordered.Insert(toIndex, moved);
			this.AllTenants = reordered.ToArray();
			return true;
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
