using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;
using HighTorqueMotorPlugin.Services;

namespace HighTorqueMotorPlugin.Transports;

/// <summary>
/// Direct serial driver for STM32 VCP ASCII USB-FDCAN adapters (VID:PID 0483:5740, e.g. COM20).
/// Live-verified against hardware:
///   TX: can ext {id:x} {hexdata}\r\n
///   ACK: OK / ERR [message]
///   RX: rcv {id:x} {hexdata} [flags...]   (e.g. rcv 30100 01 E b F r f-1)
/// </summary>
public sealed partial class UsbFdcanSerialTransport : IHighTorqueTransport
{
    private readonly string _portName;
    private readonly int _baudRate;
    private readonly CanAddress _virtualAddress;
    private readonly SemaphoreSlim _txLock = new(1, 1);
    private readonly object _ackLock = new();

    private Win32SerialPort? _port;
    private CancellationTokenSource? _cts;
    private Task? _rxTask;
    private CancellationTokenSource? _periodicCts;
    private Task? _periodicTask;
    private TaskCompletionSource<bool>? _pendingAck;
    private string? _lastAckError;
    private long _seq;
    private int _disconnectRaised;
    private volatile bool _intentionalClose;

    public UsbFdcanSerialTransport(string portName, int baudRate = 4000000)
    {
        _portName = portName;
        _baudRate = baudRate;
        _virtualAddress = new CanAddress($"usbfdcan:{portName}", 0);
    }

    public string Name => $"UsbFdcan ({_portName})";
    public bool IsConnected => _port is { IsOpen: true } && Volatile.Read(ref _disconnectRaised) == 0;
    public bool SupportsFd => true;
    public event Action<CanRecord>? FrameReceived;
    public event Action<string>? Disconnected;

    public void Open()
    {
        if (IsConnected) return;
        _intentionalClose = false;
        Interlocked.Exchange(ref _disconnectRaised, 0);
        _port = Win32SerialPort.Open(_portName, _baudRate);
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _cts = cts;
        _rxTask = Task.Run(() => RxLoopAsync(token));
    }

    public async Task SendAsync(EncodedCanFrame frame, CancellationToken ct)
    {
        if (!IsConnected || _port is not { IsOpen: true } port)
            throw new LocalizedPluginException($"{Name} is not connected.", $"{Name} 尚未连接。");

        var cmd = FormatTxCommand(frame);
        var bytes = Encoding.ASCII.GetBytes(cmd);

        await _txLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_ackLock)
            {
                _pendingAck = tcs;
                _lastAckError = null;
            }

            try
            {
                await port.WriteAsync(bytes, ct).ConfigureAwait(false);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(500);
                var ok = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (!ok)
                    throw new LocalizedPluginException($"{Name} rejected TX: {_lastAckError ?? "ERR"}", $"{Name} 拒绝发送：{_lastAckError ?? "ERR"}");
            }
            catch (IOException ex)
            {
                RaiseUnexpectedDisconnect(ex.Message);
                throw new LocalizedPluginException($"{Name} disconnected during TX: {ex.Message}", $"{Name} 发送时连接断开：{ex.Message}", ex);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new LocalizedPluginException($"{Name} TX ACK timed out for ID 0x{frame.CanId:X}.", $"{Name} 等待发送应答超时（ID 0x{frame.CanId:X}）。");
            }
            finally
            {
                lock (_ackLock)
                {
                    if (ReferenceEquals(_pendingAck, tcs))
                        _pendingAck = null;
                }
            }
        }
        finally
        {
            _txLock.Release();
        }
    }

    public async Task<int> SendBatchAsync(IReadOnlyList<EncodedCanFrame> frames, CancellationToken ct)
    {
        var accepted = 0;
        foreach (var frame in frames)
        {
            try
            {
                await SendAsync(frame, ct).ConfigureAwait(false);
                accepted++;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* continue submitting remaining frames */ }
        }
        return accepted;
    }

    public async Task StartPeriodicAsync(EncodedCanFrame frame, uint intervalMs, CancellationToken ct)
    {
        await StopPeriodicAsync(ct).ConfigureAwait(false);
        var cts = new CancellationTokenSource();
        _periodicCts = cts;
        var period = TimeSpan.FromMilliseconds(Math.Max(1u, intervalMs));
        _periodicTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(period);
            while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
            {
                try { await SendAsync(frame, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch { /* swallow transient serial errors during periodic loop */ }
            }
        }, cts.Token);
    }

    public async Task StopPeriodicAsync(CancellationToken ct)
    {
        var cts = Interlocked.Exchange(ref _periodicCts, null);
        var task = Interlocked.Exchange(ref _periodicTask, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            if (task is not null)
            {
                try { await task.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            cts.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _intentionalClose = true;
        await StopPeriodicAsync(CancellationToken.None).ConfigureAwait(false);

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_rxTask is not null)
            {
                try { await _rxTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            _cts.Dispose();
            _cts = null;
        }

        lock (_ackLock)
        {
            _pendingAck?.TrySetCanceled();
            _pendingAck = null;
        }

        _port?.Dispose();
        _port = null;
        _txLock.Dispose();
    }

    public static string FormatTxCommand(EncodedCanFrame frame)
    {
        var hex = Convert.ToHexString(frame.Data).ToLowerInvariant();
        return $"can ext {frame.CanId:x} {hex}\r\n";
    }

    public static bool TryParseRcvLine(string line, CanAddress address, ulong timestampUs, out CanRecord record)
    {
        record = null!;
        var match = RcvRegex().Match(line.Trim());
        if (!match.Success)
            return false;

        if (!uint.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id))
            return false;

        var hexData = match.Groups[2].Value;
        if (hexData.Length % 2 != 0)
            return false;

        byte[] data;
        try { data = Convert.FromHexString(hexData); }
        catch (FormatException) { return false; }

        var flagsText = match.Groups[3].Value;
        var flags = FrameFlags.Extended;
        if (string.IsNullOrEmpty(flagsText))
        {
            flags |= FrameFlags.Fd;
        }
        else
        {
            var tokens = flagsText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var isStd = tokens.Any(t => t == "S");
            if (isStd) flags = FrameFlags.None;
            if (tokens.Any(t => t == "F")) flags |= FrameFlags.Fd;
            if (tokens.Any(t => t == "B")) flags |= FrameFlags.Brs;
            if (tokens.Any(t => t == "R")) flags |= FrameFlags.Remote;
        }

        record = new CanRecord(address, 1, id, flags, data, data.Length, FrameKind.Rx, timestampUs, "usbfdcan");
        return true;
    }

    private async Task RxLoopAsync(CancellationToken ct)
    {
        var readBuf = new byte[4096];
        var lineBuf = new StringBuilder(256);

        while (!ct.IsCancellationRequested && _port is { IsOpen: true } port)
        {
            int n;
            try
            {
                n = await port.ReadAsync(readBuf, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                RaiseUnexpectedDisconnect(ex.Message);
                break;
            }

            if (n <= 0)
            {
                try { await Task.Delay(1, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            for (var i = 0; i < n; i++)
            {
                var ch = (char)readBuf[i];
                if (ch is '\r' or '\n')
                {
                    if (lineBuf.Length > 0)
                    {
                        HandleLine(lineBuf.ToString());
                        lineBuf.Clear();
                    }
                }
                else
                {
                    if (lineBuf.Length < 1024)
                        lineBuf.Append(ch);
                }
            }
        }
    }

    private void RaiseUnexpectedDisconnect(string reason)
    {
        if (_intentionalClose)
            return;
        if (Interlocked.Exchange(ref _disconnectRaised, 1) != 0)
            return;

        lock (_ackLock)
        {
            _pendingAck?.TrySetCanceled();
            _pendingAck = null;
        }
        try { _port?.Dispose(); } catch { }
        _port = null;
        Disconnected?.Invoke(reason);
    }

    private void HandleLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return;

        if (OkRegex().IsMatch(trimmed))
        {
            lock (_ackLock) _pendingAck?.TrySetResult(true);
            return;
        }

        if (ErrRegex().IsMatch(trimmed))
        {
            lock (_ackLock)
            {
                _lastAckError = trimmed;
                _pendingAck?.TrySetResult(false);
            }
            return;
        }

        var ts = (ulong)Interlocked.Increment(ref _seq);
        if (TryParseRcvLine(trimmed, _virtualAddress, ts, out var record))
        {
            FrameReceived?.Invoke(record);
        }
    }

    [GeneratedRegex(@"^OK\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex OkRegex();

    [GeneratedRegex(@"^ERR\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex ErrRegex();

    [GeneratedRegex(@"^rcv\s+([0-9a-fA-F]{1,8})\s+([0-9a-fA-F]+)(?:\s+(.*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex RcvRegex();
}
