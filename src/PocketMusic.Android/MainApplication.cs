using Android.Content;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Logging;
using PocketMusic.ViewModels;

namespace PocketMusic.Android;

[Application]
public class MainApplication : AvaloniaAndroidApplication<App>
{
    public MainApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    /// <summary>
    /// The container shared by every Android component of the app: they all run in this process.
    /// </summary>
    public static IServiceProvider Services => App.Services
        ?? throw new InvalidOperationException("MainApplication has not been created yet.");

    public override void OnCreate()
    {
        App.Services ??= BuildServices(this);
        base.OnCreate();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }

    private static ServiceProvider BuildServices(Context context)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging
            .AddProvider(new LogcatLoggerProvider())
            .SetMinimumLevel(LogLevel.Debug));

        services.AddSingleton(context);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<MainViewModel>();

        return services.BuildServiceProvider();
    }
}
