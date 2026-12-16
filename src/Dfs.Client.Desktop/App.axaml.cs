using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Dfs.Client.Core;
using Dfs.Client.Desktop.ViewModels;

namespace Dfs.Client.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var client = new DfsClient();
            var mainVm = new MainViewModel(client, endpoint => new DfsClient(new DfsClientOptions
            {
                MetadataEndpoints = DfsClientOptions.ParseEndpoints(endpoint),
                TlsCaCertificatePath = DfsClientOptions.FromEnvironment().TlsCaCertificatePath,
                RequireTls = DfsClientOptions.FromEnvironment().RequireTls
            }), useBackblazeUi: true);
            desktop.Exit += (_, _) => mainVm.Dispose();
            desktop.MainWindow = new MainWindow(mainVm);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
