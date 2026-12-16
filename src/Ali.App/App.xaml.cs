using System.Windows;

namespace Ali.App;

public partial class App : Application
{
    internal const string PrimaryMutexName = @"Local\AutoLanguageInterpreter.SingleInstance";
    internal const string LegacyMutexName = @"Local\AudioLiveInterpreter.SingleInstance";

    private IDisposable? _instanceLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceLock = InstanceLock.TryAcquireAll(PrimaryMutexName, LegacyMutexName);
        if (_instanceLock is null)
        {
            MessageBox.Show("Auto Language Interpreter (ALI)가 이미 실행 중입니다.", "Auto Language Interpreter (ALI)",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        new MainWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceLock?.Dispose();
        _instanceLock = null;
        base.OnExit(e);
    }
}
