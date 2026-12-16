using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MudBlazor;
using MudBlazor.Services;
using sportal.EmbeddedBlazorContentHelpers;
using sportal.Services;

namespace sportal
{
	public class Startup
	{
		public Startup(IConfiguration configuration)
		{
			Configuration = configuration;
		}

		public IConfiguration Configuration { get; }

		// This method gets called by the runtime. Use this method to add services to the container.
		// For more information on how to configure your application, visit https://go.microsoft.com/fwlink/?LinkID=398940
		public void ConfigureServices(IServiceCollection services)
		{
			services.AddRazorPages();
			services.AddServerSideBlazor();
			services.AddSingleton<UserService>();
			services.AddSingleton<JWTService>();
			services.AddMudServices(config =>
			{
				config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.TopRight;
				config.SnackbarConfiguration.PreventDuplicates = false;
				config.SnackbarConfiguration.NewestOnTop = true;
				config.SnackbarConfiguration.ShowCloseIcon = false;
				config.SnackbarConfiguration.VisibleStateDuration = 5000;
				config.SnackbarConfiguration.SnackbarVariant = Variant.Filled;
			});
		}

		// This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
		public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
		{
			if (env.IsDevelopment())
			{
				app.UseDeveloperExceptionPage();
			}
			else
			{
				app.UseExceptionHandler("/Error");
			}

			app.UseStaticFiles();
			// blazor.server.js is embedded in this assembly (see sportal.csproj), so the
			// executable works without a wwwroot folder next to it.
			app.UseStaticFiles(new StaticFileOptions()
			{
				FileProvider = new Microsoft.Extensions.FileProviders.EmbeddedFileProvider(typeof(Startup).Assembly, "sportal.framework"),
				RequestPath = "/_framework",
			});
			app.UseStaticFiles(new StaticFileOptions()
			{
				FileProvider = new Microsoft.Extensions.FileProviders.EmbeddedFileProvider(typeof(Startup).Assembly, "sportal.mudblazor"),
				RequestPath = "/_content/MudBlazor",
			});
			app.UseStaticFiles(new StaticFileOptions()
			{
				FileProvider = new EmbeddedBlazorContentProvider(typeof(sportal_static_content.EmptyClass).Assembly),
				RequestPath = EmbeddedBlazorContentConst.RequestPath.Remove(0, 1),
			});

			app.UseRouting();

			app.UseEndpoints(endpoints =>
			{
				endpoints.MapBlazorHub();
				endpoints.MapFallbackToPage("/_Host");
			});
		}
	}
}
