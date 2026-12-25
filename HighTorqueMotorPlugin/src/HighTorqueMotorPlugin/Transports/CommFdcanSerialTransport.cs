using System.Buffers.Binary;
using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;
using HighTorqueMotorPlugin.Services;

namespace HighTorqueMotorPlugin.Transports;

/// <summary>
/// Direct serial driver for HighTorque CommFdcan binary bridge (VID:PID CAF1:FFFF).
/// Matches vendor/hightorque_fdcan/src/canport.cpp and src/crc.cpp.
/// </summary>
public sealed class CommFdcanSerialTransport : IHighTorqueTransport
{
    public const byte ProtocolHead = 0xF7;
    public const int HeaderSize = 6;
    public const int FdcanStateSize = 3;

    public const byte ModeCommVersion = 1;
    public const byte ModeCommInit = 2;
    public const byte ModeCacheNum = 4;
    public const byte ModeFdcanPass = 10;

    private static readonly byte[] Crc8Table =
    [
        0x00, 0x5e, 0xbc, 0xe2, 0x61, 0x3f, 0xdd, 0x83, 0xc2, 0x9c, 0x7e, 0x20, 0xa3, 0xfd, 0x1f, 0x41,
        0x9d, 0xc3, 0x21, 0x7f, 0xfc, 0xa2, 0x40, 0x1e, 0x5f, 0x01, 0xe3, 0xbd, 0x3e, 0x60, 0x82, 0xdc,
        0x23, 0x7d, 0x9f, 0xc1, 0x42, 0x1c, 0xfe, 0xa0, 0xe1, 0xbf, 0x5d, 0x03, 0x80, 0xde, 0x3c, 0x62,
        0xbe, 0xe0, 0x02, 0x5c, 0xdf, 0x81, 0x63, 0x3d, 0x7c, 0x22, 0xc0, 0x9e, 0x1d, 0x43, 0xa1, 0xff,
        0x46, 0x18, 0xfa, 0xa4, 0x27, 0x79, 0x9b, 0xc5, 0x84, 0xda, 0x38, 0x66, 0xe5, 0xbb, 0x59, 0x07,
        0xdb, 0x85, 0x67, 0x39, 0xba, 0xe4, 0x06, 0x58, 0x19, 0x47, 0xa5, 0xfb, 0x78, 0x26, 0xc4, 0x9a,
        0x65, 0x3b, 0xd9, 0x87, 0x04, 0x5a, 0xb8, 0xe6, 0xa7, 0xf9, 0x1b, 0x45, 0xc6, 0x98, 0x7a, 0x24,
        0xf8, 0xa6, 0x44, 0x1a, 0x99, 0xc7, 0x25, 0x7b, 0x3a, 0x64, 0x86, 0xd8, 0x5b, 0x05, 0xe7, 0xb9,
        0x8c, 0xd2, 0x30, 0x6e, 0xed, 0xb3, 0x51, 0x0f, 0x4e, 0x10, 0xf2, 0xac, 0x2f, 0x71, 0x93, 0xcd,
        0x11, 0x4f, 0xad, 0xf3, 0x70, 0x2e, 0xcc, 0x92, 0xd3, 0x8d, 0x6f, 0x31, 0xb2, 0xec, 0x0e, 0x50,
        0xaf, 0xf1, 0x13, 0x4d, 0xce, 0x90, 0x72, 0x2c, 0x6d, 0x33, 0xd1, 0x8f, 0x0c, 0x52, 0xb0, 0xee,
        0x32, 0x6c, 0x8e, 0xd0, 0x53, 0x0d, 0xef, 0xb1, 0xf0, 0xae, 0x4c, 0x12, 0x91, 0xcf, 0x2d, 0x73,
        0xca, 0x94, 0x76, 0x28, 0xab, 0xf5, 0x17, 0x49, 0x08, 0x56, 0xb4, 0xea, 0x69, 0x37, 0xd5, 0x8b,
        0x57, 0x09, 0xeb, 0xb5, 0x36, 0x68, 0x8a, 0xd4, 0x95, 0xcb, 0x29, 0x77, 0xf4, 0xaa, 0x48, 0x16,
        0xe9, 0xb7, 0x55, 0x0b, 0x88, 0xd6, 0x34, 0x6a, 0x2b, 0x75, 0x97, 0xc9, 0x4a, 0x14, 0xf6, 0xa8,
        0x74, 0x2a, 0xc8, 0x96, 0x15, 0x4b, 0xa9, 0xf7, 0xb6, 0xe8, 0x0a, 0x54, 0xd7, 0x89, 0x6b, 0x35
    ];

    private readonly string _portName;
    private readonly CanAddress _virtualAddress;
    private readonly SemaphoreSlim _txLock = new(1, 1);
    private readonly object _waitLock = new();
    private readonly Dictionary<byte, TaskCompletionSource<byte[]>> _cmdWaiters = [];

    private Win32SerialPort? _port;
    private CancellationTokenSource? _cts;
    private Task? _rxTask;
    private CancellationTokenSource? _periodicCts;
    private Task? _periodicTask;
    private long _seq;
    private int _disconnectRaised;
    private volatile bool _intentionalClose;

    public CommFdcanSerialTransport(string portName)
    {
        _portName = portName;
        _virtualAddress = new CanAddress($"commfdcan:{portName}", 0);
    }

    public string Name => $"CommFdcan ({_portName})";
    public bool IsConnected => _port is { IsOpen: true } && Volatile.Read(ref _disconnectRaised) == 0;
    public bool SupportsFd => true;
    public event Action<CanRecord>? FrameReceived;
    public event Action<string>? Disconnected;

    public async Task OpenAsync(CancellationToken ct)
    {
        if (IsConnected) return;
        _intentionalClose = false;
        Interlocked.Exchange(ref _disconnectRaised, 0);
        _port = Win32SerialPort.Open(_portName, 4000000);
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _cts = cts;
        _rxTask = Task.Run(() => RxLoopAsync(token));

        var ver = await RequestCommandAsync(ModeCommVersion, [], ct).ConfigureAwait(false);
        if (ver.Length >= 3)
        {
            var major = ver[2];
            if (major < 6)
                throw new LocalizedPluginException(
                    $"CommFdcan board firmware v{ver[2]}.{ver[1]}.{ver[0]} is too low (require >= 6.0.0).",
                    $"通信板固件版本 v{ver[2]}.{ver[1]}.{ver[0]} 过低（要求 >= 6.0.0）。");
        }

        await RequestCommandAsync(ModeCommInit, [], ct).ConfigureAwait(false);
        await RequestCommandAsync(ModeCacheNum, [4], ct).ConfigureAwait(false);

        // Initialize FDCAN pass-through (send_flag = 0), sent twice matching vendor/hightorque_fdcan/src/canport.cpp fdcan_init()
        var initPayload = new byte[] { 0x07 }; // brs=1, fdcan=1, ext=1, send=0
        await WritePacketAsync(ModeFdcanPass, initPayload, ct).ConfigureAwait(false);
        await Task.Delay(10, ct).ConfigureAwait(false);
        await WritePacketAsync(ModeFdcanPass, initPayload, ct).ConfigureAwait(false);
    }

    public async Task SendAsync(EncodedCanFrame frame, CancellationToken ct)
    {
        var pkt = BuildPassPacket([frame]);
        await WriteRawAsync(pkt, ct).ConfigureAwait(false);
    }

    public async Task<int> SendBatchAsync(IReadOnlyList<EncodedCanFrame> frames, CancellationToken ct)
    {
        if (frames.Count == 0) return 0;
        var pkt = BuildPassPacket(frames);
        await WriteRawAsync(pkt, ct).ConfigureAwait(false);
        return frames.Count;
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
                catch { }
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
        _port?.Dispose();
        _port = null;
        _txLock.Dispose();
    }

    public static byte Crc8Ccitt(ReadOnlySpan<byte> data)
    {
        byte crc = 0xFF;
        foreach (var b in data)
            crc = Crc8Table[crc ^ b];
        return crc;
    }

    public static byte AlignFdcanLength(bool isFd, int length)
    {
        if (!isFd && length > 8) return 8;
        if (length <= 8) return (byte)Math.Max(0, length);
        if (length <= 12) return 12;
        if (length <= 16) return 16;
        if (length <= 20) return 20;
        if (length <= 24) return 24;
        if (length <= 32) return 32;
        if (length <= 48) return 48;
        return 64;
    }

    public static byte[] BuildPacket(byte cmd, ReadOnlySpan<byte> payload)
    {
        var pkt = new byte[HeaderSize + payload.Length];
        pkt[0] = ProtocolHead;
        pkt[1] = cmd;
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(2, 2), (ushort)payload.Length);
        pkt[4] = Crc8Ccitt(pkt.AsSpan(1, 3));
        pkt[5] = Crc8Ccitt(payload);
        payload.CopyTo(pkt.AsSpan(HeaderSize));
        return pkt;
    }

    public static byte[] BuildPassPacket(IReadOnlyList<EncodedCanFrame> frames)
    {
        using var ms = new MemoryStream();
        foreach (var f in frames)
        {
            var isFd = (f.Flags & FrameFlags.Fd) != 0;
            var isBrs = (f.Flags & FrameFlags.Brs) != 0;
            var isExt = (f.Flags & FrameFlags.Extended) != 0;
            var alignedLen = AlignFdcanLength(isFd, f.Data.Length);

            var hdr = new byte[6];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), f.CanId);
            byte cfg = 0x08; // send_flag = 1
            if (isBrs) cfg |= 0x01;
            if (isFd) cfg |= 0x02;
            if (isExt) cfg |= 0x04;
            hdr[4] = cfg;
            hdr[5] = alignedLen;
            ms.Write(hdr, 0, hdr.Length);

            var body = new byte[alignedLen];
            Buffer.BlockCopy(f.Data, 0, body, 0, Math.Min(f.Data.Length, alignedLen));
            ms.Write(body, 0, body.Length);
        }
        return BuildPacket(ModeFdcanPass, ms.ToArray());
    }

    public static IReadOnlyList<CanRecord> ParsePassFrames(ReadOnlySpan<byte> data, CanAddress address, ulong timestampUs)
    {
        var list = new List<CanRecord>();
        var idx = 0;
        while (idx + 6 <= data.Length)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(idx, 4));
            var cfg = data[idx + 4];
            var len = data[idx + 5];
            idx += 6;
            if (len > 64 || idx + len > data.Length)
                break;

            var payload = data.Slice(idx, len).ToArray();
            idx += len;

            var flags = FrameFlags.None;
            if ((cfg & 0x04) != 0) flags |= FrameFlags.Extended;
            if ((cfg & 0x02) != 0) flags |= FrameFlags.Fd;
            if ((cfg & 0x01) != 0) flags |= FrameFlags.Brs;

            list.Add(new CanRecord(address, 1, id, flags, payload, len, FrameKind.Rx, timestampUs, "commfdcan"));
        }
        return list;
    }

    private async Task<byte[]> RequestCommandAsync(byte cmd, byte[] payload, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waitLock) _cmdWaiters[cmd] = tcs;
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await WritePacketAsync(cmd, payload, ct).ConfigureAwait(false);
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(150);
                try { return await tcs.Task.WaitAsync(t.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            throw new LocalizedPluginException(
                $"CommFdcan command 0x{cmd:X2} timed out on {_portName}.",
                $"通信板握手命令 0x{cmd:X2} 超时（{_portName}）。");
        }
        finally
        {
            lock (_waitLock) _cmdWaiters.Remove(cmd);
        }
    }

    private Task WritePacketAsync(byte cmd, ReadOnlySpan<byte> payload, CancellationToken ct) =>
        WriteRawAsync(BuildPacket(cmd, payload), ct);

    private async Task WriteRawAsync(byte[] packet, CancellationToken ct)
    {
        if (!IsConnected || _port is not { IsOpen: true } port)
            throw new LocalizedPluginException($"{Name} is not connected.", $"{Name} 尚未连接。");
        await _txLock.WaitAsync(ct).ConfigureAwait(false);
        try { await port.WriteAsync(packet, ct).ConfigureAwait(false); }
        catch (IOException ex)
        {
            RaiseUnexpectedDisconnect(ex.Message);
            throw new LocalizedPluginException($"{Name} disconnected during TX: {ex.Message}", $"{Name} 发送时连接断开：{ex.Message}", ex);
        }
        finally { _txLock.Release(); }
    }

    private async Task RxLoopAsync(CancellationToken ct)
    {
        var readBuf = new byte[4096];
        var streamBuf = new List<byte>(4096);

        while (!ct.IsCancellationRequested && _port is { IsOpen: true } port)
        {
            int n;
            try { n = await port.ReadAsync(readBuf, ct).ConfigureAwait(false); }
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

            for (var i = 0; i < n; i++) streamBuf.Add(readBuf[i]);
            DrainPackets(streamBuf);
        }
    }

    private void RaiseUnexpectedDisconnect(string reason)
    {
        if (_intentionalClose)
            return;
        if (Interlocked.Exchange(ref _disconnectRaised, 1) != 0)
            return;

        lock (_waitLock)
        {
            foreach (var tcs in _cmdWaiters.Values)
                tcs.TrySetCanceled();
            _cmdWaiters.Clear();
        }
        try { _port?.Dispose(); } catch { }
        _port = null;
        Disconnected?.Invoke(reason);
    }

    private void DrainPackets(List<byte> buf)
    {
        while (buf.Count >= HeaderSize)
        {
            var headIdx = buf.IndexOf(ProtocolHead);
            if (headIdx < 0)
            {
                buf.Clear();
                return;
            }
            if (headIdx > 0)
                buf.RemoveRange(0, headIdx);

            if (buf.Count < HeaderSize)
                return;

            var hdr = buf.Take(HeaderSize).ToArray();
            if (hdr[4] != Crc8Ccitt(hdr.AsSpan(1, 3)))
            {
                buf.RemoveAt(0);
                continue;
            }

            var len = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(2, 2));
            if (len > 600)
            {
                buf.RemoveAt(0);
                continue;
            }
            if (buf.Count < HeaderSize + len)
                return;

            var payload = buf.Skip(HeaderSize).Take(len).ToArray();
            if (hdr[5] != Crc8Ccitt(payload))
            {
                buf.RemoveAt(0);
                continue;
            }

            buf.RemoveRange(0, HeaderSize + len);
            HandlePacket(hdr[1], payload);
        }
    }

    private void HandlePacket(byte cmd, byte[] payload)
    {
        var body = payload.Length > FdcanStateSize ? payload.AsSpan(FdcanStateSize) : ReadOnlySpan<byte>.Empty;
        if (cmd == ModeFdcanPass)
        {
            var ts = (ulong)Interlocked.Increment(ref _seq);
            foreach (var rec in ParsePassFrames(body, _virtualAddress, ts))
                FrameReceived?.Invoke(rec);
            return;
        }

        lock (_waitLock)
        {
            if (_cmdWaiters.TryGetValue(cmd, out var tcs))
                tcs.TrySetResult(body.ToArray());
        }
    }
}
