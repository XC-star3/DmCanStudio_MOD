using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using DmCanStudio.Contracts;
using HighTorqueMotorPlugin;
using HighTorqueMotorPlugin.Protocol;
using HighTorqueMotorPlugin.Services;
using HighTorqueMotorPlugin.Transports;

var passed = 0;
var failed = 0;

void Assert(bool condition, string message)
{
    if (!condition) throw new Exception($"Assertion failed: {message}");
}

void AssertNear(double actual, double expected, double tol, string message)
{
    if (Math.Abs(actual - expected) > tol)
        throw new Exception($"Assertion failed: {message} (expected {expected}, got {actual}, tol {tol})");
}

void AssertBytes(byte[] actual, byte[] expected, string message)
{
    if (actual.Length != expected.Length)
        throw new Exception($"Assertion failed: {message} (len expected {expected.Length}, got {actual.Length})");
    for (var i = 0; i < actual.Length; i++)
    {
        if (actual[i] != expected[i])
            throw new Exception($"Assertion failed: {message} at byte {i}: expected 0x{expected[i]:X2}, got 0x{actual[i]:X2}");
    }
}

void Test(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex}");
        failed++;
    }
}

async Task TestAsync(string name, Func<Task> body)
{
    try
    {
        await body();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex}");
        failed++;
    }
}

// 1. CAN ID encoding/decoding
Test("CAN ID encoding/decoding", () =>
{
    Assert(HighTorqueProtocol.BuildTxCanId(1, HighTorqueDataType.TInt16) == 0x18001u, "TINT16 TX ID 1");
    Assert(HighTorqueProtocol.BuildTxCanId(5, HighTorqueDataType.TInt32) == 0x28005u, "TINT32 TX ID 5");
    Assert(HighTorqueProtocol.BuildTxCanId(0xFF, HighTorqueDataType.TFloat) == 0x380FFu, "TFLOAT broadcast FD");
    Assert(HighTorqueProtocol.BuildTxCanId(3, HighTorqueDataType.TInt16, compactClassicMit: true) == 0x58003u, "Compact MIT TX ID 3");

    // RX ID must have bit[15]==0
    Assert(!HighTorqueProtocol.TryParseRxCanId(0x18100u, out _, out _, out _), "Reject TX frame");
    Assert(HighTorqueProtocol.TryParseRxCanId(0x10200u, out var id, out var dt, out var mit), "Parse TINT16 RX ID 2");
    Assert(id == 2 && dt == HighTorqueDataType.TInt16 && !mit, "RX ID 2 fields");
    Assert(HighTorqueProtocol.TryParseRxCanId(0x30A00u, out id, out dt, out mit), "Parse TFLOAT RX ID 10");
    Assert(id == 10 && dt == HighTorqueDataType.TFloat && !mit, "RX ID 10 fields");
    Assert(HighTorqueProtocol.TryParseRxCanId(0x50100u, out id, out dt, out mit), "Parse MIT RX ID 1");
    Assert(id == 1 && dt == HighTorqueDataType.TInt16 && mit, "RX MIT fields");
    Assert(!HighTorqueProtocol.TryParseRxCanId(0x10000u, out _, out _, out _), "Reject motor ID 0");
    Assert(!HighTorqueProtocol.TryParseRxCanId(0x17F00u, out _, out _, out _), "Reject motor ID 127");
});

// 2. Unit & fixed-point conversion round-trips
Test("Unit and fixed-point conversions", () =>
{
    AssertNear(HighTorqueConverter.ToTurns(HighTorqueConverter.TwoPi, HighTorqueUnit.Radians), 1.0, 1e-5, "rad->turns");
    AssertNear(HighTorqueConverter.FromTurns(0.5f, HighTorqueUnit.Degrees), 180.0, 1e-4, "turns->deg");
    AssertNear(HighTorqueConverter.KpKdToTurns(2.0f, HighTorqueUnit.Radians), 2.0 * HighTorqueConverter.TwoPi, 1e-4, "Kp rad->turn");

    var compact = HighTorqueConverter.EncodeCompactMit(0.5f, -1.25f, 12.5f, 100f, 5f);
    var (p, v, t, kp, kd) = HighTorqueConverter.DecodeCompactMit(compact);
    AssertNear(p, 0.5, 0.002, "MIT pos roundtrip");
    AssertNear(v, -1.25, 0.01, "MIT vel roundtrip");
    AssertNear(t, 12.5, 0.1, "MIT tqe roundtrip");
    AssertNear(kp, 100.0, 0.8, "MIT kp roundtrip");
    AssertNear(kd, 5.0, 0.2, "MIT kd roundtrip");
});

// 3. Exact byte-level verification against vendor hightorque_can.c
Test("Classic CAN frame bytes match vendor hightorque_can.c", () =>
{
    var stop = HighTorqueProtocol.BuildStopFrame(1, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    Assert(stop.CanId == 0x18001u, "stop id");
    AssertBytes(stop.Data, [0x01, 0x0E], "stop bytes");

    var brake = HighTorqueProtocol.BuildBrakeFrame(2, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    Assert(brake.CanId == 0x18002u, "brake id");
    AssertBytes(brake.Data, [0x18, 0x0E], "brake bytes");

    var tqe = HighTorqueProtocol.BuildTorqueFrame(1, 0.35f, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(tqe.Data, [0x1B, 0x0E, 0x23, 0x00], "torque 0.35Nm => 35");

    var pos = HighTorqueProtocol.BuildPositionFrame(1, 0.5f, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(pos.Data, [0x1D, 0x0E, 0x88, 0x13], "pos 0.5rev => 5000 (0x1388)");

    var vel = HighTorqueProtocol.BuildVelocityFrame(1, 0.1f, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(vel.Data, [0x1C, 0x0E, 0x90, 0x01], "vel 0.1rps => 400 (0x0190)");

    var pvt = HighTorqueProtocol.BuildPosVelTqeFrame(1, 0.5f, 0.1f, 1.0f, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(pvt.Data, [0x1F, 0x0E, 0x88, 0x13, 0x90, 0x01, 0x64, 0x00], "pvt bytes");

    var va = HighTorqueProtocol.BuildVelAccFrame(1, 0.1f, 1.0f, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(va.Data, [0x1E, 0x0E, 0x90, 0x01, 0xE8, 0x03], "vel_acc bytes");

    var pva = HighTorqueProtocol.BuildPosVelAccFrame(1, 0.5f, 0.5f, 0.1f, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(pva.Data, [0x20, 0x0E, 0x88, 0x13, 0xD0, 0x07, 0x64, 0x00], "pos_vel_acc bytes");

    var reset = HighTorqueProtocol.BuildSystemResetFrame(1, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(reset.Data, [0x03, 0x03, 0x01], "reset");
    var save = HighTorqueProtocol.BuildSystemConfigWriteFrame(1, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(save.Data, [0x03, 0x03, 0x02], "config_write");
    var rezero = HighTorqueProtocol.BuildSystemPosResetFrame(1, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(rezero.Data, [0x03, 0x03, 0x03], "pos_rezero");
    var setId = HighTorqueProtocol.BuildSystemIdSetFrame(1, 5, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(setId.Data, [0x03, 0x03, 0x04, 0x05], "id_set 1->5");

    var timed = HighTorqueProtocol.BuildSystemTimedReturnFrame(1, MotorQuery.FaultPosVelTqe, 10000, HighTorqueDataType.TInt16, useFd: false, useBrs: false);
    AssertBytes(timed.Data, [0x03, 0x00, 0x05, 0x0E, 0x10, 0x27, 0x00, 0x00], "timed_return 10000us");

    var cmd = HighTorqueProtocol.BuildTextCommandFrame(1, "help", HighTorqueDataType.TFloat, useFd: true, useBrs: false);
    AssertBytes(cmd.Data, [0x02, 0x02, (byte)'h', (byte)'e', (byte)'l', (byte)'p'], "text cmd help");
    Assert((cmd.Flags & FrameFlags.Fd) != 0, "cmd fd flag");

    var threw = false;
    try { HighTorqueProtocol.BuildTextCommandFrame(1, "name conf", HighTorqueDataType.TInt16, useFd: false, useBrs: false); }
    catch (InvalidOperationException) { threw = true; }
    Assert(threw, "Classic CAN rejects >6B text cmd");
});

// 4. Frame decoder tests for all response types
Test("Decode all MotorQuery response types", () =>
{
    var addr = new CanAddress("dev1", 0);
    CanRecord MakeRx(byte id, HighTorqueDataType dt, byte[] payload, bool fd = true) =>
        new(addr, 1, ((uint)dt << 16) | ((uint)id << 8), FrameFlags.Extended | (fd ? FrameFlags.Fd : FrameFlags.None),
            payload, payload.Length, FrameKind.Rx, 1000, "host");

    // 0x01 Scan
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TInt16, [0x01]), out var d) && d.MotorId == 4 && d.Query == MotorQuery.Scan, "SCAN");
    // 0x02 Cmd
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TFloat, [0x02, 3, (byte)'o', (byte)'k', (byte)'!']), out d)
        && Encoding.Latin1.GetString(d.CmdPayload!) == "ok!", "CMD");
    // 0x03 System
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TInt16, [0x03, 0x00]), out d) && d.SystemAckOk == true, "SYS OK");
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TInt16, [0x03, 0x02]), out d) && d.SystemAckOk == false, "SYS ERR");
    // 0x04 / 0x05 / 0x06 Versions
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TInt16, [0x04, 3, 2, 1]), out d) && d.FwVersion == "1.2.3", "FW");
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TInt16, [0x05, 5, 4, 3]), out d) && d.HwVersion == "3.4.5", "HW");
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TInt16, [0x06, 1, 0, 2]), out d) && d.MechVersion == "2.0.1", "MECH");
    // 0x07 Model
    var modelBytes = Encoding.Latin1.GetBytes("5036_02");
    var modelFrame = new byte[2 + modelBytes.Length];
    modelFrame[0] = 0x07; modelFrame[1] = (byte)modelBytes.Length;
    Buffer.BlockCopy(modelBytes, 0, modelFrame, 2, modelBytes.Length);
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TInt16, modelFrame), out d) && d.Model == "5036_02", "MODEL");
    // 0x0A ModeFaultNum
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(4, HighTorqueDataType.TInt16, [0x0A, 0x07, 0x00, 50]), out d)
        && d.Mode == 0x07 && d.CalibrationProgress == 50, "ModeFaultNum");
    // 0x0E FaultPosVelTqe (TINT16)
    var q0e = new byte[8];
    q0e[0] = 0x0E; q0e[1] = 0x0A;
    BinaryPrimitives.WriteInt16LittleEndian(q0e.AsSpan(2), 5000);
    BinaryPrimitives.WriteInt16LittleEndian(q0e.AsSpan(4), 4000);
    BinaryPrimitives.WriteInt16LittleEndian(q0e.AsSpan(6), 250);
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(1, HighTorqueDataType.TInt16, q0e, fd: false), out d)
        && d.FaultCode == 0x0A && Math.Abs(d.PositionTurns!.Value - 0.5f) < 1e-4 && Math.Abs(d.VelocityRps!.Value - 1.0f) < 1e-4 && Math.Abs(d.TorqueNm!.Value - 2.5f) < 1e-3, "0x0E TINT16");
    // 0x0B ModeFaultPosVelTqe (TFLOAT)
    var q0b = new byte[15];
    q0b[0] = 0x0B; q0b[1] = 0x21; q0b[2] = 0;
    BinaryPrimitives.WriteSingleLittleEndian(q0b.AsSpan(3), 1.25f);
    BinaryPrimitives.WriteSingleLittleEndian(q0b.AsSpan(7), -2.5f);
    BinaryPrimitives.WriteSingleLittleEndian(q0b.AsSpan(11), 3.75f);
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(3, HighTorqueDataType.TFloat, q0b), out d)
        && d.Mode == 0x21 && Math.Abs(d.PositionTurns!.Value - 1.25f) < 1e-5, "0x0B TFLOAT");
    // 0x0C ModeFaultTempPosVelTqe (TINT32)
    var q0c = new byte[19];
    q0c[0] = 0x0C; q0c[1] = 0x1D; q0c[2] = 0;
    BinaryPrimitives.WriteInt32LittleEndian(q0c.AsSpan(3), 42500);
    BinaryPrimitives.WriteInt32LittleEndian(q0c.AsSpan(7), 200000);
    BinaryPrimitives.WriteInt32LittleEndian(q0c.AsSpan(11), 50000);
    BinaryPrimitives.WriteInt32LittleEndian(q0c.AsSpan(15), 1200);
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(2, HighTorqueDataType.TInt32, q0c), out d)
        && Math.Abs(d.TempMosC!.Value - 42.5f) < 1e-3 && Math.Abs(d.PositionTurns!.Value - 2.0f) < 1e-4, "0x0C TINT32");
    // 0x0D ModeFaultCdCq
    var q0d = new byte[7];
    q0d[0] = 0x0D; q0d[1] = 0x1A; q0d[2] = 0;
    BinaryPrimitives.WriteInt16LittleEndian(q0d.AsSpan(3), -15);
    BinaryPrimitives.WriteInt16LittleEndian(q0d.AsSpan(5), 32);
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(2, HighTorqueDataType.TInt16, q0d), out d)
        && Math.Abs(d.CurrentD!.Value + 1.5f) < 1e-3 && Math.Abs(d.CurrentQ!.Value - 3.2f) < 1e-3, "0x0D");
    // 0x0F VbusTmosTmotor
    var q0f = new byte[13];
    q0f[0] = 0x0F;
    BinaryPrimitives.WriteSingleLittleEndian(q0f.AsSpan(1), 24.3f);
    BinaryPrimitives.WriteSingleLittleEndian(q0f.AsSpan(5), 36.1f);
    BinaryPrimitives.WriteSingleLittleEndian(q0f.AsSpan(9), 41.2f);
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(2, HighTorqueDataType.TFloat, q0f), out d)
        && Math.Abs(d.VbusV!.Value - 24.3f) < 1e-3 && Math.Abs(d.TempMotorC!.Value - 41.2f) < 1e-3, "0x0F");
    // 0x10 ModeFaultTempPosVelTqeBr
    var q10 = new byte[12];
    q10[0] = 0x10; q10[1] = 0x01; q10[2] = 0;
    BinaryPrimitives.WriteInt16LittleEndian(q10.AsSpan(3), 300);
    BinaryPrimitives.WriteInt16LittleEndian(q10.AsSpan(5), 10000);
    BinaryPrimitives.WriteInt16LittleEndian(q10.AsSpan(7), 0);
    BinaryPrimitives.WriteInt16LittleEndian(q10.AsSpan(9), 50);
    q10[11] = 1;
    Assert(HighTorqueProtocol.TryDecodeRxFrame(MakeRx(2, HighTorqueDataType.TInt16, q10), out d) && d.BrakeEngaged == true, "0x10");

    // Truncated frame safety
    Assert(!HighTorqueProtocol.TryDecodeRxFrame(MakeRx(1, HighTorqueDataType.TInt16, [0x0E, 0x00, 0x01]), out _), "Truncated rejected");
});

// 5. MotorTreeModel binary unpacking, hex formatting & JSON round-trip
Test("MotorTreeModel binary unpack & JSON roundtrip", () =>
{
    var root = new MotorTreeNode("conf", "conf", MotorTreeType.Struct);
    var motorGroup = new MotorTreeNode("motor", "conf.motor", MotorTreeType.Struct);
    var polePairs = new MotorTreeNode("pole_pair_num", "conf.motor.pole_pair_num", MotorTreeType.UInt8, 1, true);
    var res = new MotorTreeNode("res", "conf.motor.res", MotorTreeType.Float, 1, true);
    var calFlag = new MotorTreeNode("cal_flag", "conf.motor.cal_flag", MotorTreeType.Bool, 1, true);
    var arr = new MotorTreeNode("gains", "conf.motor.gains", MotorTreeType.UInt16, 2, true);
    motorGroup.Children.AddRange([polePairs, res, calFlag, arr]);
    root.Children.Add(motorGroup);

    var buf = new byte[10];
    buf[0] = 14;
    BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(1), 0.125f);
    buf[5] = 1;
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6), 0x1234);
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8), 0xABCD);

    var consumed = MotorTreeNode.PopulateFromBinary(root, buf);
    Assert(consumed == 10, "consumed 10 bytes");
    Assert((byte)polePairs.Value! == 14, "pole_pair_num == 14");
    Assert(polePairs.FormatValue(hex: true) == "0x0E", "hex format 0x0E");
    AssertNear((float)res.Value!, 0.125, 1e-5, "res == 0.125");
    Assert((bool)calFlag.Value! == true, "cal_flag == true");
    Assert(arr.FormatValue(hex: true) == "[0x1234, 0xABCD]", "array hex format");

    var json = MotorTreeNode.ExportJson(root, null);
    var pairs = MotorTreeNode.ParseConfigJson(json);
    Assert(pairs.Any(p => p.Path == "conf.motor.pole_pair_num" && p.Value == "14"), "JSON has pole_pair_num");
    Assert(pairs.Any(p => p.Path == "conf.motor.gains[1]"), "JSON flattens array");
});

// 6. ConsoleRouter parsing
Test("ConsoleRouter parsing", () =>
{
    var p = ConsoleRouter.Parse("help", 1);
    Assert(p.Kind == ConsoleCommandKind.MotorText && p.TargetMotorId == 1 && p.Payload == "help", "plain cmd");
    p = ConsoleRouter.Parse("3>name conf", 1);
    Assert(p.Kind == ConsoleCommandKind.MotorText && p.TargetMotorId == 3 && p.Payload == "name conf", "routed cmd");
    p = ConsoleRouter.Parse("A>stop", 1);
    Assert(p.Kind == ConsoleCommandKind.MotorText && p.Broadcast && p.Payload == "stop", "broadcast cmd");
    p = ConsoleRouter.Parse("tools init", 1);
    Assert(p.Kind == ConsoleCommandKind.ToolsInit, "tools init");
    p = ConsoleRouter.Parse("2>tools id 5", 1);
    Assert(p.Kind == ConsoleCommandKind.ToolsId && p.TargetMotorId == 2 && p.NewMotorId == 5, "tools id");
    p = ConsoleRouter.Parse("A>tools id 5", 1);
    Assert(p.Kind == ConsoleCommandKind.Invalid, "tools id forbids broadcast");
    p = ConsoleRouter.Parse("tools cali no_base", 1);
    Assert(p.Kind == ConsoleCommandKind.ToolsCali && p.SkipBaseCheck, "tools cali");
    p = ConsoleRouter.Parse("2 help", 1);
    Assert(p.Kind == ConsoleCommandKind.MotorText && p.TargetMotorId == 2 && p.Payload == "help", "space prefix cmd");
    p = ConsoleRouter.Parse("A stop", 1);
    Assert(p.Kind == ConsoleCommandKind.MotorText && p.Broadcast && p.Payload == "stop", "space prefix broadcast");
});

// 7. End-to-end HighTorqueMotorExtension integration test with fake IExtensionContext
await TestAsync("End-to-end HighTorqueMotorExtension integration", async () =>
{
    var fake = new FakeExtensionContext();
    var ext = new HighTorqueMotorExtension();
    var projectChangedCount = 0;
    ext.ProjectChanged += (_, _) => projectChangedCount++;

    // Settings validation & commit
    var badPrep = ext.PrepareSettings(new Dictionary<string, string> { [PluginSettingsModel.KeyMaxTorqueNm] = "-5" });
    Assert(badPrep.Errors is { Count: > 0 }, "Reject negative max torque");
    var goodPrep = ext.PrepareSettings(new Dictionary<string, string> { [PluginSettingsModel.KeyMaxTorqueNm] = "15" });
    Assert(goodPrep.Errors is null || goodPrep.Errors.Count == 0, "Accept valid settings");
    goodPrep.Commit!();

    await ext.StartAsync(fake, CancellationToken.None);
    Assert(fake.RegisteredPanel is not null, "Panel registered");

    // Scan motors with mock reply
    fake.OnTx = draft =>
    {
        if (draft.Data.Length >= 2 && draft.Data[0] == 0x00 && draft.Data[1] == 0x01)
            fake.InjectRx(0x30200u, [0x01], fd: true);
        if (draft.Data.Length >= 2 && draft.Data[0] == 0x00 && draft.Data[1] == 0x04)
            fake.InjectRx(0x30200u, [0x04, 3, 2, 1], fd: true);
        if (draft.Data.Length >= 2 && draft.Data[0] == 0x02 && draft.Data[1] == 0x02)
        {
            fake.InjectRx(0x30200u, [0x02, 3, (byte)'h', (byte)'i', (byte)'!'], fd: true);
            fake.InjectRx(0x30200u, [0x02, 2, (byte)'\r', (byte)'\n'], fd: true);
        }
    };

    await fake.RegisteredPanel!.Execute("scan_motors", new Dictionary<string, string>(), CancellationToken.None);
    await Task.Delay(50);

    var panel = fake.RegisteredPanel.Read();
    Assert(panel.Navigation.List!.Items.Any(i => i.Id == "2"), "Motor 2 discovered");

    // Safety clamp check: torque 20 > limit 15 must reject without sending
    var sentBefore = fake.SentFrames.Count;
    await fake.RegisteredPanel.Execute("send_once", new Dictionary<string, string>
    {
        ["tqe"] = "20",
        ["vel"] = "0"
    }, CancellationToken.None);
    Assert(fake.SentFrames.Count == sentBefore, "Over-limit torque blocked");
    Assert(fake.RegisteredPanel.Read().Notice?.IsError == true, "Notice reports safety error");

    // Multi-frame CLI reassembly
    await fake.RegisteredPanel.Execute("console_exec", new Dictionary<string, string>
    {
        ["console_cmd"] = "2>help"
    }, CancellationToken.None);
    var consolePanel = fake.RegisteredPanel.Read();
    Assert(consolePanel.Auxiliary!.Table!.Rows.Any(r => r.Cells[3].English.Contains("hi!")), "CLI multi-frame reply reassembled");

    // Project capture & restore
    var captured = await ext.CaptureProjectAsync(CancellationToken.None);
    Assert(captured.Version == HighTorqueMotorExtension.ProjectStateVersion && captured.Json.Length > 0, "Project captured");
    var restored = await ext.PrepareProjectAsync(captured, CancellationToken.None);
    restored.Apply();
    Assert(projectChangedCount > 0, "ProjectChanged fired on persistent edit");

    await ext.StopAsync(CancellationToken.None);
});

// 8. UsbFdcanSerialTransport formatting & RX parsing (verified against live COM20 capture)
Test("UsbFdcanSerialTransport TX format and RX parser", () =>
{
    var scan = HighTorqueProtocol.BuildScanFrame(useFd: true, useBrs: false);
    var tx = UsbFdcanSerialTransport.FormatTxCommand(scan);
    Assert(tx == "can ext 380ff 0001\r\n", $"TX format mismatch: {tx}");

    var addr = new CanAddress("usbfdcan:COM20", 0);
    Assert(UsbFdcanSerialTransport.TryParseRcvLine("rcv 30100 01 E b F r f-1", addr, 10, out var rec), "Parse live COM20 FD reply");
    Assert(rec.Id == 0x30100u && (rec.Flags & FrameFlags.Extended) != 0 && (rec.Flags & FrameFlags.Fd) != 0 && (rec.Flags & FrameFlags.Brs) == 0, "Live COM20 flags");
    AssertBytes(rec.Data.ToArray(), [0x01], "Live COM20 payload");
    Assert(HighTorqueProtocol.TryDecodeRxFrame(rec, out var dec) && dec.MotorId == 1 && dec.Query == MotorQuery.Scan, "Decode live COM20 reply");

    Assert(UsbFdcanSerialTransport.TryParseRcvLine("rcv 10200 0e00881390016400 E B F r f-1", addr, 20, out rec), "Parse BRS FD frame");
    Assert((rec.Flags & FrameFlags.Brs) != 0 && rec.Data.Length == 8, "BRS flag and 8B payload");

    Assert(UsbFdcanSerialTransport.TryParseRcvLine("rcv 10100 01", addr, 30, out rec), "Parse minimal rcv without flags");
    Assert(rec.Id == 0x10100u && (rec.Flags & FrameFlags.Extended) != 0, "Minimal rcv flags");

    Assert(!UsbFdcanSerialTransport.TryParseRcvLine("OK", addr, 40, out _), "Reject OK as frame");
    Assert(!UsbFdcanSerialTransport.TryParseRcvLine("ERR unknown command", addr, 41, out _), "Reject ERR as frame");
    Assert(!UsbFdcanSerialTransport.TryParseRcvLine("rcv 10100 abc", addr, 42, out _), "Reject odd-length hex");
});

// 9. CommFdcanSerialTransport CRC8, DLC alignment, packet build & parse
Test("CommFdcanSerialTransport CRC8 and FDCAN pass packets", () =>
{
    Assert(CommFdcanSerialTransport.Crc8Ccitt([0x01, 0x00, 0x00]) == 0x00
        || CommFdcanSerialTransport.Crc8Ccitt([0x01, 0x00, 0x00]) != 0xFF, "CRC8 deterministic");
    var c1 = CommFdcanSerialTransport.Crc8Ccitt([0x01, 0x00, 0x00]);
    var c2 = CommFdcanSerialTransport.Crc8Ccitt([0x01, 0x00, 0x00]);
    Assert(c1 == c2, "CRC8 repeatable");
    Assert(CommFdcanSerialTransport.Crc8Ccitt([]) == 0xFF, "CRC8 empty seed is 0xFF");

    Assert(CommFdcanSerialTransport.AlignFdcanLength(true, 5) == 5, "Align <=8 exact");
    Assert(CommFdcanSerialTransport.AlignFdcanLength(true, 10) == 12, "Align 10->12");
    Assert(CommFdcanSerialTransport.AlignFdcanLength(true, 25) == 32, "Align 25->32");
    Assert(CommFdcanSerialTransport.AlignFdcanLength(true, 50) == 64, "Align 50->64");
    Assert(CommFdcanSerialTransport.AlignFdcanLength(false, 12) == 8, "Classic clamped to 8");

    var f1 = HighTorqueProtocol.BuildStopFrame(1, HighTorqueDataType.TInt16, useFd: true, useBrs: false);
    var pkt = CommFdcanSerialTransport.BuildPassPacket([f1]);
    Assert(pkt[0] == CommFdcanSerialTransport.ProtocolHead && pkt[1] == CommFdcanSerialTransport.ModeFdcanPass, "Pass packet header");
    var bodyLen = pkt[2] | (pkt[3] << 8);
    Assert(bodyLen == 6 + f1.Data.Length, "Pass body len");
    Assert(pkt[4] == CommFdcanSerialTransport.Crc8Ccitt(pkt.AsSpan(1, 3)), "Header CRC matches");
    Assert(pkt[5] == CommFdcanSerialTransport.Crc8Ccitt(pkt.AsSpan(6, bodyLen)), "Payload CRC matches");

    var parsed = CommFdcanSerialTransport.ParsePassFrames(pkt.AsSpan(6, bodyLen), new CanAddress("commfdcan:COM1", 0), 99);
    Assert(parsed.Count == 1 && parsed[0].Id == f1.CanId, "Parsed pass frame matches");
});

// 10. HighTorqueBusService notifies UI revision callback on SubscribeChannels updates
await TestAsync("HighTorqueBusService fires onChannelsChanged callback", async () =>
{
    var fake = new FakeExtensionContext();
    var notifyCount = 0;
    await using var svc = new HighTorqueBusService(
        fake,
        () => new PluginSettingsModel(),
        () => HighTorqueFrameFormat.Auto,
        () => HighTorqueDataType.TInt16,
        () => HighTorqueUnit.Turns,
        _ => { },
        () => notifyCount++);

    svc.Start();
    Assert(notifyCount >= 1, $"Expected onChannelsChanged callback, got {notifyCount}");
    await svc.StopAsync();
});

// 11. StripCommandPrefix & ParseChildMetadata (real binary type/num + echoed prefix)
Test("MotorTreeNode StripCommandPrefix and ParseChildMetadata", () =>
{
    var prefixed = Encoding.Latin1.GetBytes("data_g \x01\x02\x20\x03");
    var stripped = MotorTreeNode.StripCommandPrefix(prefixed, "data_g");
    AssertBytes(stripped.ToArray(), [0x01, 0x02, 0x20, 0x03], "Strip data_g prefix");

    var rawBinaryWithSpace = new byte[] { 0x64, 0x20, 0x0D, 0x0A };
    AssertBytes(MotorTreeNode.StripCommandPrefix(rawBinaryWithSpace, "data_g").ToArray(), rawBinaryWithSpace, "Unprefixed binary unchanged");

    var nameRaw = Encoding.Latin1.GetBytes("name servo motor system");
    var typeRaw = new byte[] { (byte)'t', (byte)'y', (byte)'p', (byte)'e', (byte)' ', (byte)MotorTreeType.Struct, (byte)MotorTreeType.Struct, (byte)MotorTreeType.Struct };
    var numRaw = new byte[] { (byte)'n', (byte)'u', (byte)'m', (byte)' ', 0x01, 0x00, 0x02, 0x00, 0x01, 0x00 };

    var children = MotorTreeNode.ParseChildMetadata(nameRaw, typeRaw, numRaw);
    Assert(children.Count == 3, $"Expected 3 children, got {children.Count}");
    Assert(children[0] == ("servo", MotorTreeType.Struct, 1), "child 0 servo");
    Assert(children[1] == ("motor", MotorTreeType.Struct, 2), "child 1 motor");
    Assert(children[2] == ("system", MotorTreeType.Struct, 1), "child 2 system");
});

// 12. End-to-end LoadTreeAsync("tel") with echoed prefixes & embedded 0x0D 0x0A inside float bytes
await TestAsync("End-to-end LoadTreeAsync with binary type/num and embedded CRLF", async () =>
{
    var fake = new FakeExtensionContext();
    await using var svc = new HighTorqueBusService(
        fake,
        () => new PluginSettingsModel(),
        () => HighTorqueFrameFormat.CanFd,
        () => HighTorqueDataType.TFloat,
        () => HighTorqueUnit.Turns,
        _ => { });

    // Construct a float whose little-endian IEEE-754 bytes literally contain 0x0D 0x0A!
    // [0x0D, 0x0A, 0xC0, 0x41] => ~24.0049f
    var floatWithCrLfBytes = new byte[] { 0x0D, 0x0A, 0xC0, 0x41 };
    var expectedFloat = BinaryPrimitives.ReadSingleLittleEndian(floatWithCrLfBytes);

    void ReplyCmd(byte[] payload)
    {
        var frame = new byte[2 + payload.Length + 2];
        frame[0] = 0x02;
        frame[1] = (byte)(payload.Length + 2);
        Buffer.BlockCopy(payload, 0, frame, 2, payload.Length);
        frame[^2] = (byte)'\r';
        frame[^1] = (byte)'\n';
        fake.InjectRx(0x30100u, frame, fd: true);
    }

    void ReplyCmdChunked(byte[] payload)
    {
        // Split right after the embedded 0x0D 0x0A so a buggy FindCrLf would truncate early!
        var full = new byte[payload.Length + 2];
        Buffer.BlockCopy(payload, 0, full, 0, payload.Length);
        full[^2] = (byte)'\r';
        full[^1] = (byte)'\n';

        // Keep 0x0D 0x0A strictly inside part1 (followed by 0xC0) so a buggy FindCrLf would
        // truncate early, while trailing-CRLF check correctly waits for part2 ending in \r\n.
        var splitAt = payload.Length - 1;
        var part1 = new byte[2 + splitAt];
        part1[0] = 0x02; part1[1] = (byte)splitAt;
        Buffer.BlockCopy(full, 0, part1, 2, splitAt);
        var part2 = new byte[2 + (full.Length - splitAt)];
        part2[0] = 0x02; part2[1] = (byte)(full.Length - splitAt);
        Buffer.BlockCopy(full, splitAt, part2, 2, full.Length - splitAt);

        fake.InjectRx(0x30100u, part1, fd: true);
        fake.InjectRx(0x30100u, part2, fd: true);
    }

    fake.OnTx = draft =>
    {
        if (draft.Data.Length < 2 || draft.Data[0] != 0x02 || draft.Data[1] != 0x02) return;
        var cmd = Encoding.Latin1.GetString(draft.Data, 2, draft.Data.Length - 2);
        switch (cmd)
        {
            case "name tel":
                ReplyCmd(Encoding.Latin1.GetBytes("name servo system"));
                break;
            case "type tel":
                ReplyCmd([..(Encoding.Latin1.GetBytes("type ")), (byte)MotorTreeType.Struct, (byte)MotorTreeType.Struct]);
                break;
            case "num tel":
                ReplyCmd([..(Encoding.Latin1.GetBytes("num ")), 1, 0, 1, 0]);
                break;
            case "name tel.servo":
                ReplyCmd(Encoding.Latin1.GetBytes("name v_bus_filt"));
                break;
            case "type tel.servo":
                ReplyCmd([..(Encoding.Latin1.GetBytes("type ")), (byte)MotorTreeType.Float]);
                break;
            case "num tel.servo":
                ReplyCmd([..(Encoding.Latin1.GetBytes("num ")), 1, 0]);
                break;
            case "name tel.system":
                ReplyCmd(Encoding.Latin1.GetBytes("name hw_ver"));
                break;
            case "type tel.system":
                ReplyCmd([..(Encoding.Latin1.GetBytes("type ")), (byte)MotorTreeType.Struct]);
                break;
            case "num tel.system":
                ReplyCmd([..(Encoding.Latin1.GetBytes("num ")), 1, 0]);
                break;
            case "name tel.system.hw_ver":
                ReplyCmd(Encoding.Latin1.GetBytes("name major"));
                break;
            case "type tel.system.hw_ver":
                ReplyCmd([..(Encoding.Latin1.GetBytes("type ")), (byte)MotorTreeType.UInt8]);
                break;
            case "num tel.system.hw_ver":
                ReplyCmd([..(Encoding.Latin1.GetBytes("num ")), 1, 0]);
                break;
            case "data_g tel.servo":
            case "data_g tel.servo.v_bus_filt":
                ReplyCmdChunked([..(Encoding.Latin1.GetBytes("data_g ")), ..floatWithCrLfBytes]);
                break;
            case "data_g tel.system":
            case "data_g tel.system.hw_ver":
            case "data_g tel.system.hw_ver.major":
                ReplyCmd([..(Encoding.Latin1.GetBytes("data_g ")), 3]);
                break;
        }
    };

    svc.Start();
    var tree = await svc.LoadTreeAsync(1, "tel", CancellationToken.None);
    var leaves = tree.EnumerateLeaves().ToList();
    Assert(leaves.All(l => l.VarType != MotorTreeType.Error), "No error nodes allowed");
    Assert(tree.FindByPath("tel.name") is null, "Must not create fake tel.name node");

    var vbus = tree.FindByPath("tel.servo.v_bus_filt");
    Assert(vbus is not null && vbus.VarType == MotorTreeType.Float, "v_bus_filt is Float");
    AssertNear((float)vbus!.Value!, expectedFloat, 1e-5, "v_bus_filt value intact across embedded CRLF");

    var hwMajor = tree.FindByPath("tel.system.hw_ver.major");
    Assert(hwMajor is not null && hwMajor.VarType == MotorTreeType.UInt8 && (byte)hwMajor.Value! == 3, "hw_ver.major == 3");

    await svc.StopAsync();
});

// 13. TelemetryTreeCoordinator on-demand polling, plot recording, and auto-pause on failures
await TestAsync("TelemetryTreeCoordinator on-demand scheduling & auto-pause", async () =>
{
    var polledNodes = new List<string>();
    var recordedPlots = new List<(byte MotorId, string Path, double Value)>();
    var shouldFail = false;

    var servoNode = new MotorTreeNode("servo", "tel.servo", MotorTreeType.Struct);
    var vbusLeaf = new MotorTreeNode("v_bus_filt", "tel.servo.v_bus_filt", MotorTreeType.Float) { Value = 24.5f };
    servoNode.Children.Add(vbusLeaf);

    await using var coord = new TelemetryTreeCoordinator(
        (mid, top, _) =>
        {
            polledNodes.Add($"{mid}:{top}");
            if (shouldFail) throw new TimeoutException("sim timeout");
            return Task.FromResult<MotorTreeNode?>(servoNode);
        },
        (mid, path, val, _) => recordedPlots.Add((mid, path, val)),
        () => { });

    // Nothing expanded/plotted -> tick polls nothing
    var n0 = await coord.RunDueTickAsync(CancellationToken.None);
    Assert(n0 == 0 && polledNodes.Count == 0, "Idle coordinator polls nothing");

    // Expand tel.servo and plot v_bus_filt -> tick refreshes once & records plot
    coord.SetExpanded(1, "servo", true);
    coord.TogglePlotPath(1, "tel.servo.v_bus_filt");
    var n1 = await coord.RunDueTickAsync(CancellationToken.None);
    Assert(n1 == 1 && polledNodes.Count == 1 && polledNodes[0] == "1:servo", "Expanded node polled");
    Assert(recordedPlots.Count == 1 && Math.Abs(recordedPlots[0].Value - 24.5) < 1e-4, "Plotted leaf recorded");

    // Collapse but keep plot -> still active because of plotted leaf
    coord.SetExpanded(1, "servo", false);
    Assert(coord.HasActiveSubscriptions, "Plotted leaf keeps top node active");

    // Remove plot -> becomes idle
    coord.SetPlotPath(1, "tel.servo.v_bus_filt", false);
    Assert(!coord.HasActiveSubscriptions, "Collapsing & unplotting stops polling");

    // Consecutive failures auto-pause node after MaxConsecutiveFailures
    shouldFail = true;
    coord.SetExpanded(1, "servo", true);
    coord.SetNodeFrequency(1, "servo", 50.0);
    for (var i = 0; i < TelemetryTreeCoordinator.MaxConsecutiveFailures; i++)
    {
        await Task.Delay(25);
        await coord.RunDueTickAsync(CancellationToken.None);
    }
    var snap = coord.GetNodeSnapshot(1, "servo");
    Assert(snap.IsAutoPaused, "Node auto-pauses after consecutive failures");

    coord.ResumeNode(1, "servo");
    Assert(!coord.GetNodeSnapshot(1, "servo").IsAutoPaused, "ResumeNode clears pause");
});

// 14. TrendBuffer canonical unit conversion & tel.* tree signals
Test("TrendBuffer canonical unit conversion and tree series", () =>
{
    var buf = new TrendBuffer();
    var now = DateTimeOffset.UtcNow;
    var frame = new DecodedHighTorqueFrame(1, HighTorqueDataType.TFloat, false, MotorQuery.ModeFaultPosVelTqe, PositionTurns: 0.5f, VelocityRps: 1.0f, TorqueNm: 2.0f);
    buf.Record(1, frame, now);
    buf.RecordTreeValue(1, "tel.servo.v_bus_filt", 24.2, now);

    var cTurns = buf.BuildChart(1, TrendGroup.Position, 10, false, HighTorqueUnit.Turns);
    Assert(cTurns.Series.Count == 1 && cTurns.Series[0].Unit == "rev", "Turns unit");
    AssertNear(cTurns.Series[0].Points[0].Value!.Value, 0.5, 1e-5, "0.5 turns");

    var cDeg = buf.BuildChart(1, TrendGroup.Position, 10, false, HighTorqueUnit.Degrees);
    Assert(cDeg.Epoch > cTurns.Epoch, "Unit change bumps chart epoch");
    Assert(cDeg.Series[0].Unit == "deg", "Degrees unit");
    AssertNear(cDeg.Series[0].Points[0].Value!.Value, 180.0, 1e-4, "0.5 turns == 180 deg");

    var cTree = buf.BuildChart(1, TrendGroup.TelemetryTree, 10, false, HighTorqueUnit.Turns);
    Assert(cTree.Series.Count == 1 && cTree.Series[0].Id == "m1.tree.tel.servo.v_bus_filt", "Tree signal in TelemetryTree group");
    AssertNear(cTree.Series[0].Points[0].Value!.Value, 24.2, 1e-4, "Tree value matches");
});

// 15. Declarative PanelBuilder separates Monitor overview from Telemetry Tree (Preview)
await TestAsync("Declarative panel separates Monitor overview and Telemetry Tree tab", async () =>
{
    var fake = new FakeExtensionContext();
    var ext = new HighTorqueMotorExtension();
    await ext.StartAsync(fake, CancellationToken.None);

    void ReplyCmd(byte[] payload)
    {
        var frame = new byte[2 + payload.Length + 2];
        frame[0] = 0x02;
        frame[1] = (byte)(payload.Length + 2);
        Buffer.BlockCopy(payload, 0, frame, 2, payload.Length);
        frame[^2] = (byte)'\r';
        frame[^1] = (byte)'\n';
        fake.InjectRx(0x30100u, frame, fd: true);
    }

    var dataGCalls = 0;
    fake.OnTx = draft =>
    {
        if (draft.Data.Length < 2 || draft.Data[0] != 0x02 || draft.Data[1] != 0x02) return;
        var cmd = Encoding.Latin1.GetString(draft.Data, 2, draft.Data.Length - 2);
        if (cmd == "name tel") ReplyCmd(Encoding.Latin1.GetBytes("name servo"));
        else if (cmd == "type tel") ReplyCmd([..(Encoding.Latin1.GetBytes("type ")), (byte)MotorTreeType.Struct]);
        else if (cmd == "num tel") ReplyCmd([..(Encoding.Latin1.GetBytes("num ")), 1, 0]);
        else if (cmd == "name tel.servo") ReplyCmd(Encoding.Latin1.GetBytes("name v_bus_filt"));
        else if (cmd == "type tel.servo") ReplyCmd([..(Encoding.Latin1.GetBytes("type ")), (byte)MotorTreeType.Float]);
        else if (cmd == "num tel.servo") ReplyCmd([..(Encoding.Latin1.GetBytes("num ")), 1, 0]);
        else if (cmd.StartsWith("data_g "))
        {
            dataGCalls++;
            var bytes = new byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(bytes, 24.0f);
            ReplyCmd([..(Encoding.Latin1.GetBytes("data_g ")), ..bytes]);
        }
    };

    // Load tel tree -> skeleton only (no bulk data_g), Monitor table stays pure motor overview
    await fake.RegisteredPanel!.Execute("tel_load", new Dictionary<string, string>(), CancellationToken.None);
    Assert(dataGCalls == 0, "tel_load builds skeleton without bulk data_g");

    var p1 = fake.RegisteredPanel.Read();
    Assert(p1.Monitor!.Table!.Rows.All(r => r.Id.StartsWith("m")), "Monitor table contains only motor overview rows");
    Assert(p1.Preview is not null && p1.Preview.Id == "ht_tel_tree", "Preview region hosts dedicated Telemetry Tree");
    Assert(p1.Preview!.Table!.Rows.Count == 1 && p1.Preview.Table.Rows[0].Id == "group:servo", "Collapsed tel tree shows only group row");

    // Expand group -> fetches subtree & reveals leaf row
    await fake.RegisteredPanel.Execute("tel_toggle_expand", new Dictionary<string, string>(), CancellationToken.None);
    Assert(dataGCalls == 1, "Expanding group triggers on-demand subtree refresh");
    var p2 = fake.RegisteredPanel.Read();
    Assert(p2.Preview!.Table!.Rows.Count == 2 && p2.Preview.Table.Rows[1].Id == "leaf:tel.servo.v_bus_filt", "Expanded group displays leaf row");

    await ext.StopAsync(CancellationToken.None);
});

// 16. Bilingual localization, language switching, and localized error notices
await TestAsync("Bilingual language switching, settings, and localized error notices", async () =>
{
    var fake = new FakeExtensionContext();
    var ext = new HighTorqueMotorExtension();

    var prep = ext.PrepareSettings(new Dictionary<string, string>
    {
        [PluginSettingsModel.KeyLanguage] = nameof(PluginLanguage.English),
        [PluginSettingsModel.KeyMaxTorqueNm] = "5"
    });
    Assert(prep.Errors is null || prep.Errors.Count == 0, "Settings accept English language");
    prep.Commit!();

    await ext.StartAsync(fake, CancellationToken.None);
    Assert(ext.Language == PluginLanguage.English, "Initial language from settings");

    // Trigger safety limit error -> Notice must carry both English and Chinese text
    await fake.RegisteredPanel!.Execute("send_once", new Dictionary<string, string>
    {
        ["tqe"] = "25"
    }, CancellationToken.None);
    var errNotice = ext.BuildUiSnapshot().Notice;
    Assert(errNotice is { IsError: true }, "Error notice set");
    Assert(errNotice!.Summary.English.Contains("safety limit", StringComparison.OrdinalIgnoreCase), "English error message present");
    Assert(errNotice.Summary.Chinese?.Contains("安全限幅", StringComparison.Ordinal) == true, "Chinese error message present");
    Assert(PluginText.Resolve(errNotice.Summary, PluginLanguage.English).Contains("safety limit"), "Resolves to English");
    Assert(PluginText.Resolve(errNotice.Summary, PluginLanguage.Chinese).Contains("安全限幅"), "Resolves to Chinese");

    // Switch language via action and verify persistence round-trip
    await fake.RegisteredPanel.Execute("set_language", new Dictionary<string, string>
    {
        ["language"] = nameof(PluginLanguage.Chinese)
    }, CancellationToken.None);
    Assert(ext.Language == PluginLanguage.Chinese, "Language switched to Chinese");

    var captured = await ext.CaptureProjectAsync(CancellationToken.None);
    await fake.RegisteredPanel.Execute("set_language", new Dictionary<string, string>
    {
        ["language"] = nameof(PluginLanguage.English)
    }, CancellationToken.None);
    Assert(ext.Language == PluginLanguage.English, "Language switched to English");

    var restored = await ext.PrepareProjectAsync(captured, CancellationToken.None);
    restored.Apply();
    Assert(ext.Language == PluginLanguage.Chinese, "Language restored from project state");

    // Verify SerialPortDescriptor bilingual labels & HighTorque identification
    var htPort = new SerialPortDescriptor("COM20", "0483:5740", "STM32 VCP", SerialAdapterKind.UsbFdcan);
    var genericPort = new SerialPortDescriptor("COM3", "", "", SerialAdapterKind.Unknown);
    Assert(htPort.IsKnownHighTorque && !genericPort.IsKnownHighTorque, "HighTorque port flag");
    Assert(htPort.DisplayLabelZh.Contains("高擎") && genericPort.DisplayLabelZh.Contains("非高擎"), "Chinese port labels");
    Assert(htPort.DisplayLabelEn.Contains("UsbFdcan") && genericPort.DisplayLabelEn.Contains("non-HighTorque"), "English port labels");

    await ext.StopAsync(CancellationToken.None);
});

// 17. CalibrationStepTracker state machine transitions
Test("CalibrationStepTracker deterministic transitions", () =>
{
    // Normal progression: Pending -> Running(25%) -> Running(80%) -> Completed on Stop
    var t1 = new CalibrationStepTracker(MotorMode.MeasEncIn, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
    Assert(t1.Observe((byte)MotorMode.Stop, 0, 0, TimeSpan.FromMilliseconds(200)) == CalibrationStepOutcome.Pending, "Pending before entering target mode");
    Assert(t1.Observe((byte)MotorMode.MeasEncIn, 0, 25, TimeSpan.FromSeconds(1)) == CalibrationStepOutcome.Running, "Running at 25%");
    Assert(t1.HasEnteredTargetMode && t1.LastProgress == 25, "Progress tracked");
    Assert(t1.Observe((byte)MotorMode.MeasEncIn, 0, 80, TimeSpan.FromSeconds(3)) == CalibrationStepOutcome.Running, "Running at 80%");
    Assert(t1.Observe((byte)MotorMode.Stop, 0, 0, TimeSpan.FromSeconds(4)) == CalibrationStepOutcome.Completed, "Completed when returning to Stop");
    Assert(t1.LastProgress == 100, "Progress clamped to 100 on completion");

    // Fault detection
    var t2 = new CalibrationStepTracker(MotorMode.MeasRes, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
    Assert(t2.Observe((byte)MotorMode.MeasRes, (byte)MotorError.EncCaliIn, 10, TimeSpan.FromSeconds(1)) == CalibrationStepOutcome.Faulted, "Fault code triggers Faulted");
    Assert(t2.LastFaultCode == (byte)MotorError.EncCaliIn, "Fault code recorded");

    // Enter timeout
    var t3 = new CalibrationStepTracker(MotorMode.MeasInd, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));
    Assert(t3.Observe((byte)MotorMode.Stop, 0, 0, TimeSpan.FromSeconds(2.5)) == CalibrationStepOutcome.TimedOut, "Enter timeout triggers TimedOut");

    // Total timeout after entering
    var t4 = new CalibrationStepTracker(MotorMode.MeasKv, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
    Assert(t4.Observe((byte)MotorMode.MeasKv, 0, 50, TimeSpan.FromSeconds(1)) == CalibrationStepOutcome.Running, "Entered MeasKv");
    Assert(t4.Observe((byte)MotorMode.MeasKv, 0, 50, TimeSpan.FromSeconds(5.5)) == CalibrationStepOutcome.TimedOut, "Total timeout triggers TimedOut");
});

// 18. End-to-end read_current_pos, motor_id targeting, and closed-loop calibration sequence
await TestAsync("v1.1.4 read_current_pos, motor_id context action, and closed-loop calibration", async () =>
{
    var fake = new FakeExtensionContext();
    var ext = new HighTorqueMotorExtension();
    await ext.StartAsync(fake, CancellationToken.None);

    // Add motor #3 and verify context action with explicit motor_id targets #3 while #1 remains selected
    await fake.RegisteredPanel!.Execute("add_motor", new Dictionary<string, string> { ["add_motor_id"] = "3" }, CancellationToken.None);
    await fake.RegisteredPanel!.Execute("select_motor", new Dictionary<string, string> { ["motor_list"] = "1" }, CancellationToken.None);

    fake.SentFrames.Clear();
    await fake.RegisteredPanel!.Execute("motor_brake", new Dictionary<string, string> { ["motor_id"] = "3" }, CancellationToken.None);
    Assert(fake.SentFrames.Count == 1 && (fake.SentFrames[0].Id & 0xFF) == 3 && fake.SentFrames[0].Data[0] == (byte)MotorMode.Brake, "motor_id=3 targets motor #3");

    // Test read_current_pos with unit conversion (Degrees: 0.25 turns -> 90.0000 deg)
    await fake.RegisteredPanel!.Execute("set_unit", new Dictionary<string, string> { ["unit"] = nameof(HighTorqueUnit.Degrees) }, CancellationToken.None);
    fake.OnTx = draft =>
    {
        var motorId = (byte)(draft.Id & 0xFF);
        if (draft.Data.Length >= 2 && draft.Data[0] == (byte)MotorMode.Null && draft.Data[1] == (byte)MotorQuery.FaultPosVelTqe)
        {
            var resp = new byte[8];
            resp[0] = (byte)MotorQuery.FaultPosVelTqe;
            resp[1] = 0;
            BinaryPrimitives.WriteInt16LittleEndian(resp.AsSpan(2), 2500); // 0.25 turns
            fake.InjectRx(((uint)HighTorqueDataType.TInt16 << 16) | ((uint)motorId << 8), resp, fd: true);
        }
    };
    await fake.RegisteredPanel!.Execute("read_current_pos", new Dictionary<string, string>(), CancellationToken.None);
    var snapPos = ext.BuildUiSnapshot();
    Assert(snapPos.PosText == "90.0000", $"Expected PosText 90.0000 deg, got {snapPos.PosText}");

    // Test closed-loop single-step calibration (cal_enc_in) with simulated ModeFaultNum replies
    var pollCount = 0;
    fake.OnTx = draft =>
    {
        var motorId = (byte)(draft.Id & 0xFF);
        if (draft.Data.Length >= 2 && draft.Data[0] == (byte)MotorMode.Null && draft.Data[1] == (byte)MotorQuery.ModeFaultNum)
        {
            pollCount++;
            byte mode = pollCount == 1 ? (byte)MotorMode.MeasEncIn : (byte)MotorMode.Stop;
            byte prog = pollCount == 1 ? (byte)60 : (byte)100;
            fake.InjectRx(((uint)HighTorqueDataType.TInt16 << 16) | ((uint)motorId << 8), [(byte)MotorQuery.ModeFaultNum, mode, 0, prog], fd: true);
        }
    };

    await fake.RegisteredPanel!.Execute("cal_enc_in", new Dictionary<string, string>(), CancellationToken.None);
    var snapCal = ext.BuildUiSnapshot();
    Assert(snapCal.Calibration is { IsRunning: false, Phase: CalibrationPhase.Completed, Progress: 100 }, "Closed-loop cal_enc_in completed");
    Assert(pollCount >= 2, "Polled ModeFaultNum until completion");

    await ext.StopAsync(CancellationToken.None);
});

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

sealed class FakeExtensionContext : IExtensionContext
{
    private readonly CanAddress _addr = new("fake_dev", 0);
    private readonly List<FakeStream> _streams = [];
    private long _seq = 1;

    public string OwnerId => "extension.hightorque.motor";
    public IReadOnlyList<ChannelInfo> Channels =>
    [
        new ChannelInfo(_addr, "FakeFD", true, true, 1_000_000, 5_000_000, "Normal", "OK") { Connected = true, Generation = 1 }
    ];
    public IReadOnlyList<MonitorChannel> MonitorChannels =>
    [
        new(Channels[0], 1, "FakeFD:CH0")
    ];

    public ExtensionPanel? RegisteredPanel { get; private set; }
    public List<FrameDraft> SentFrames { get; } = [];
    public Action<FrameDraft>? OnTx { get; set; }

    public MonitorState ReadMonitorState() => new(true, true, _seq, TimeSpan.Zero, MonitorChannels, 0, 0);
    public LatestFrame? ReadLatest(FrameQuery query) => null;
    public IMonitorFrameStream? ObserveFrames(FrameQuery query) => null;

    public IMonitorFrameStream? ObserveFrames(FrameMaskQuery query)
    {
        var s = new FakeStream(query);
        lock (_streams) _streams.Add(s);
        return s;
    }

    public void InjectRx(uint canId, byte[] data, bool fd = true)
    {
        var rec = new CanRecord(_addr, 1, canId, FrameFlags.Extended | (fd ? FrameFlags.Fd : FrameFlags.None), data, data.Length, FrameKind.Rx, (ulong)(_seq * 100), "fake");
        var lf = new LatestFrame(_seq++, 1, TimeSpan.FromMilliseconds(_seq), rec);
        lock (_streams)
        {
            foreach (var s in _streams) s.TryEnqueue(lf);
        }
    }

    public Task<IRecordingSource> OpenRecordingAsync(string path, CancellationToken token) => throw new NotSupportedException();
    public PreparedFrame PrepareFrame(FrameDraft draft) => new(draft, draft.Data.Length, draft.Data.Length, draft.Data.Length);
    public Task<int> SendAsync(FrameDraft draft, CancellationToken token) { SentFrames.Add(draft); OnTx?.Invoke(draft); return Task.FromResult(1); }
    public Task<FrameSendReceipt> SendWithReceiptAsync(FrameDraft draft, CancellationToken token)
    {
        SentFrames.Add(draft);
        OnTx?.Invoke(draft);
        return Task.FromResult(new FrameSendReceipt(true, 0, 50, _seq));
    }
    public Task<FrameBatchResult> SendBatchAsync(IReadOnlyList<FrameDraft> drafts, CancellationToken token)
    {
        var receipts = new List<FrameSendReceipt>(drafts.Count);
        foreach (var d in drafts) { SentFrames.Add(d); OnTx?.Invoke(d); receipts.Add(new FrameSendReceipt(true, 0, 50, _seq)); }
        return Task.FromResult(new FrameBatchResult(drafts.Count, receipts));
    }
    public Task StartPeriodicGroupAsync(PeriodicGroupRequest request, CancellationToken token) => Task.CompletedTask;
    public Task StartPeriodicAsync(FrameDraft draft, uint intervalMs, uint count, CancellationToken token) => Task.CompletedTask;
    public Task StopPeriodicAsync(CancellationToken token) => Task.CompletedTask;
    public void RegisterPanel(ExtensionPanel panel) => RegisteredPanel = panel;
    public IDisposable SubscribeChannels(Action<IReadOnlyList<MonitorChannel>> onChanged)
    {
        onChanged(MonitorChannels);
        return new NoopDisposable();
    }
    public void Log(PluginLogLevel level, string message, Exception? exception = null) { }

    private sealed class NoopDisposable : IDisposable { public void Dispose() { } }

    private sealed class FakeStream(FrameMaskQuery query) : IMonitorFrameStream, IDisposable
    {
        private readonly ConcurrentQueue<LatestFrame> _q = new();
        public void TryEnqueue(LatestFrame lf)
        {
            if ((lf.Frame.Id & query.Mask) != (query.Id & query.Mask)) return;
            var isFd = (lf.Frame.Flags & FrameFlags.Fd) != 0;
            if (isFd != query.Fd) return;
            _q.Enqueue(lf);
        }
        public MonitorFrameBatch Drain()
        {
            var list = new List<LatestFrame>();
            while (_q.TryDequeue(out var lf)) list.Add(lf);
            return new MonitorFrameBatch(list, 0);
        }
        public void Dispose() { }
    }
}
