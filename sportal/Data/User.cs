using System;

namespace sportal.Data
{
	[Serializable]
	public class User
	{
		public string Subject { get; private set; }

		public string DisplayName { get; private set; }

		public string Email { get; private set; }

		public string Title { get; private set; }

		public string Biography { get; private set; }

		public string Image { get; private set; }

		public string ImageURL { get; private set; }

		public string[] Groups { get; private set; }

		// True for users Sportal added to the tenant, or whose subject starts with "sportal". Only these can be deleted from Sportal.
		public bool IsSportalCreated { get; private set; }

		// The user's ID in Qlik, needed to delete them. Null for a user Qlik hasn't listed yet.
		public string QlikId { get; private set; }

		public User(string subject, string displayName, string email, string title, string biography, string image, string imageURL, string[] groups,
			string qlikId = null, bool isSportalCreated = false)
		{
			this.QlikId = qlikId;
			this.IsSportalCreated = isSportalCreated;
			this.Subject = subject;
			this.DisplayName = displayName;
			this.Email = email;
			this.Title = title;
			this.Biography = biography;
			this.Image = image;
			this.ImageURL = imageURL;
			this.Groups = groups;
		}

		public bool HasImageURL()
		{
			if (string.IsNullOrEmpty(ImageURL))
			{
				return false;
			}
			return true;
		}
	}
}
