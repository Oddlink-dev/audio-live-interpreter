using System.Windows;

namespace Tli.App;

public partial class App : Application
{
    private IDisposable? _instanceLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceLock = InstanceLock.TryAcquire(@"Local\AudioLiveInterpreter.SingleInstance");
        if (_instanceLock is null)
        {
            MessageBox.Show("Audio Live Interpreter가 이미 실행 중입니다.", "Audio Live Interpreter",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        new MainWindow().Show();
    }
}
