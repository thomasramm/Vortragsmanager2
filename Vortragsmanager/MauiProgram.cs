using Microsoft.Extensions.Logging;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		builder.Services.AddSingleton(_ => new LegacyDatabaseImporter(FileSystem.AppDataDirectory));
		builder.Services.AddSingleton<DashboardService>();
		builder.Services.AddSingleton<PlanningService>();
		builder.Services.AddSingleton<MeetingDutyService>();
		builder.Services.AddSingleton<AppSettings>();
		builder.Services.AddSingleton<ExternalBookingService>();
		builder.Services.AddSingleton(provider => new LanSyncService(provider.GetRequiredService<LegacyDatabaseImporter>(),
			provider.GetRequiredService<AppSettings>().SyncEnabled));
		builder.Services.AddSingleton<ManagementService>();
		builder.Services.AddSingleton<PlanExportService>();
		builder.Services.AddSingleton<SyncConflictService>();
		builder.Services.AddSingleton<SpeakerRequestService>();

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}
}
