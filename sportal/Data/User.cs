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

		// Runtime-only flag: never written to JSON by either serializer in the project.
		[System.Text.Json.Serialization.JsonIgnore]
		[Newtonsoft.Json.JsonIgnore]
		public bool isSportalGenerated { get; private set; }

		public User(string subject, string displayName, string email, string title, string biography, string image, string imageURL, string[] groups)
		{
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
