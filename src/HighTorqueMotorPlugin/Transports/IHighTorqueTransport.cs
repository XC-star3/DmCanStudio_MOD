using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;

namespace HighTorqueMotorPlugin.Transports;

public interface IHighTorqueTransport : IAsyncDisposable
{
    string Name { get; }
    bool IsConnected { get; }
    bool SupportsFd { get; }
    event Action<CanRecord>? FrameReceived;
    event Action<string>? Disconnected;

    Task SendAsync(EncodedCanFrame frame, CancellationToken ct);
    Task<int> SendBatchAsync(IReadOnlyList<EncodedCanFrame> frames, CancellationToken ct);
    Task StartPeriodicAsync(EncodedCanFrame frame, uint intervalMs, CancellationToken ct);
    Task StopPeriodicAsync(CancellationToken ct);
}
