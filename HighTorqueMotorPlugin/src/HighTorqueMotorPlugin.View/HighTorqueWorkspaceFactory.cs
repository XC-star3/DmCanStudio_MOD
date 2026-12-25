using Avalonia.Threading;
using DmCanStudio.Contracts;

namespace HighTorqueMotorPlugin.View;

/// <summary>
/// Entry factory for DmCanStudio native Avalonia workspace (desktopView in plugin.json).
/// </summary>
public sealed class HighTorqueWorkspaceFactory : IDesktopWorkspaceFactory
{
    public IDesktopWorkspaceSession Create(IDesktopWorkspaceContext context)
    {
        if (context.Extension is not HighTorqueMotorExtension extension)
        {
            throw new InvalidOperationException(
                $"Expected {nameof(HighTorqueMotorExtension)}, got {context.Extension?.GetType().FullName ?? "null"}.");
        }

        return new HighTorqueWorkspaceSession(extension, context.Charts, context.Lifetime);
    }
}

internal sealed class HighTorqueWorkspaceSession : IDesktopWorkspaceSession
{
    private readonly HighTorqueWorkspaceControl _view;
    private readonly CancellationTokenRegistration _lifetimeReg;
    private int _disposed;

    public HighTorqueWorkspaceSession(
        HighTorqueMotorExtension extension,
        IDesktopWorkspaceCharts charts,
        CancellationToken lifetime)
    {
        _view = new HighTorqueWorkspaceControl(extension, charts);
        _lifetimeReg = lifetime.Register(() =>
        {
            if (Dispatcher.UIThread.CheckAccess())
                _view.DetachFromHost();
            else
                Dispatcher.UIThread.Post(_view.DetachFromHost);
        });
    }

    public object View => _view;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        _lifetimeReg.Dispose();
        if (Dispatcher.UIThread.CheckAccess())
            _view.DetachFromHost();
        else
            Dispatcher.UIThread.Post(_view.DetachFromHost);

        return ValueTask.CompletedTask;
    }
}
