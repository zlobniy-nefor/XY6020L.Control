using NModbus;
using NModbus.Serial;
using System;
using System.IO.Ports;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace XY6020L.Wpf.Modbus;

public enum DevMode { RTU, TCP }

public sealed class DevConfig
{
    public DevMode Mode { get; set; } = DevMode.RTU;

    // RTU
    public string SerialPortName { get; set; } = "COM3";
    public int Baud { get; set; } = 115200;
    public Parity Parity { get; set; } = Parity.None;
    public int DataBits { get; set; } = 8;
    public StopBits StopBits { get; set; } = StopBits.One;
    public int ReadTimeoutMs { get; set; } = 800;
    public int WriteTimeoutMs { get; set; } = 800;

    // TCP
    public string TcpHost { get; set; } = "192.168.1.50";
    public int TcpPort { get; set; } = 502;

    public byte SlaveId { get; set; } = 1;
}

static class Reg
{
    public const ushort V_SET   = 0x0000;
    public const ushort I_SET   = 0x0001;
    public const ushort V_OUT   = 0x0002;
    public const ushort I_OUT   = 0x0003;
    public const ushort POWER   = 0x0004;
    public const ushort U_IN    = 0x0005;
    public const ushort PROTECT = 0x0010;
    public const ushort CVCC    = 0x0011;
    public const ushort ONOFF   = 0x0012;
    public const ushort MODEL   = 0x0016;
    public const ushort VERSION = 0x0017;

    public const ushort M0_BASE = 0x0050;
    public const ushort M_STRIDE = 0x0010;
    public const ushort M_V_SET_OFF = 0x0000;
    public const ushort M_I_SET_OFF = 0x0001;
    public const ushort EXTRACT_M = 0x001D;
}

public sealed class Snapshot
{
    public double Vset { get; init; }
    public double Iset { get; init; }
    public double Vout { get; init; }
    public double Iout { get; init; }
    public double PowerW { get; init; }
    public double Vin { get; init; }
    public string Mode { get; init; } = "CV";
    public string Protection { get; init; } = "OK";
    public bool On { get; init; }
}

public sealed class XY6020LClient
{
    private readonly DevConfig _cfg;
    public XY6020LClient(DevConfig cfg) => _cfg = cfg;

    private static ushort VToReg(double v) => (ushort)Math.Round(v * 100.0);
    private static double RegToV(ushort r) => r / 100.0;
    // Ток: 0.01 А на единицу
    private static ushort IToReg(double a) => (ushort)Math.Round(a * 100.0);
    private static double RegToI(ushort r) => r / 100.0;
    private static double RegPToW(ushort r) => r / 10.0;

    private static string ProtName(ushort code) => code switch
    {
        0 => "OK", 1 => "OVP", 2 => "OCP", 3 => "OPP", 4 => "LVP",
        5 => "OAH", 6 => "OHP", 7 => "OTP", 8 => "OEP", 9 => "OWH",
        10 => "ICP",
        _ => $"Unknown({code})"
    };

    private async Task<T> WithRtuAsync<T>(Func<IModbusSerialMaster, Task<T>> body)
    {
        using var sp = new SerialPort(_cfg.SerialPortName, _cfg.Baud, _cfg.Parity, _cfg.DataBits, _cfg.StopBits)
        {
            ReadTimeout = _cfg.ReadTimeoutMs,
            WriteTimeout = _cfg.WriteTimeoutMs,
            DtrEnable = false,
            RtsEnable = false
        };
        sp.Open();
        var factory = new ModbusFactory();
        using var adapter = new SerialPortAdapter(sp);
        using var master = factory.CreateRtuMaster(adapter);
        master.Transport.ReadTimeout = _cfg.ReadTimeoutMs;
        master.Transport.WriteTimeout = _cfg.WriteTimeoutMs;

        return await body(master);
    }

    private async Task<T> WithTcpAsync<T>(Func<IModbusMaster, Task<T>> body)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(_cfg.TcpHost, _cfg.TcpPort);
        var factory = new ModbusFactory();
        using var master = factory.CreateMaster(tcp);
        master.Transport.ReadTimeout = _cfg.ReadTimeoutMs;
        master.Transport.WriteTimeout = _cfg.WriteTimeoutMs;

        return await body(master);
    }

    private Task<T> WithMasterAsync<T>(Func<IModbusMaster, Task<T>> body)
    {
        if (_cfg.Mode == DevMode.RTU)
            return WithRtuAsync(m => body(m));
        return WithTcpAsync(body);
    }

    private Task WithMasterAsync(Func<IModbusMaster, Task> body)
    {
        if (_cfg.Mode == DevMode.RTU)
            return WithRtuAsync(async m => { await body(m); return 0; });
        return WithTcpAsync(async m => { await body(m); return 0; });
    }

    public async Task<Snapshot> ReadSnapshotAsync()
    {
        return await WithMasterAsync(async master =>
        {
            byte sid = _cfg.SlaveId;

            var vOut_iOut = await master.ReadHoldingRegistersAsync(sid, Reg.V_OUT, 2);
            var power     = await master.ReadHoldingRegistersAsync(sid, Reg.POWER, 1);
            var vin       = await master.ReadHoldingRegistersAsync(sid, Reg.U_IN, 1);
            var vset      = await master.ReadHoldingRegistersAsync(sid, Reg.V_SET, 1);
            var iset      = await master.ReadHoldingRegistersAsync(sid, Reg.I_SET, 1);
            var mode      = await master.ReadHoldingRegistersAsync(sid, Reg.CVCC, 1);
            var prot      = await master.ReadHoldingRegistersAsync(sid, Reg.PROTECT, 1);
            var onoff     = await master.ReadHoldingRegistersAsync(sid, Reg.ONOFF, 1);

            return new Snapshot
            {
                Vset = RegToV(vset[0]),
                Iset = RegToI(iset[0]),
                Vout = RegToV(vOut_iOut[0]),
                Iout = RegToI(vOut_iOut[1]),
                PowerW = RegPToW(power[0]),
                Vin = RegToV(vin[0]),
                Mode = (mode[0] == 1) ? "CC" : "CV",
                Protection = ProtName(prot[0]),
                On = onoff[0] != 0
            };
        });
    }

    public async Task ApplySetpointsAsync(double? volts, double? amps)
    {
        if (volts is null && amps is null) return;

        await WithMasterAsync(async master =>
        {
            byte sid = _cfg.SlaveId;

            if (volts is not null && amps is not null)
            {
                await master.WriteMultipleRegistersAsync(sid, Reg.V_SET, new ushort[]
                {
                    VToReg(volts.Value), IToReg(amps.Value)
                });
            }
            else if (volts is not null)
            {
                await master.WriteSingleRegisterAsync(sid, Reg.V_SET, VToReg(volts.Value));
            }
            else if (amps is not null)
            {
                await master.WriteSingleRegisterAsync(sid, Reg.I_SET, IToReg(amps.Value));
            }
        });
    }

    public async Task SetOutputAsync(bool on)
    {
        await WithMasterAsync(master =>
            master.WriteSingleRegisterAsync(_cfg.SlaveId, Reg.ONOFF, (ushort)(on ? 1 : 0))
        );
    }

    public async Task RecallMemoryAsync(int slot)
    {
        if (slot < 0 || slot > 9) throw new ArgumentOutOfRangeException(nameof(slot), "Слот должен быть 0..9.");
        await WithMasterAsync(master =>
            master.WriteSingleRegisterAsync(_cfg.SlaveId, Reg.EXTRACT_M, (ushort)slot)
        );
    }

    public async Task WriteMemoryBasicAsync(int slot, double volts, double amps)
    {
        if (slot < 0 || slot > 9) throw new ArgumentOutOfRangeException(nameof(slot), "Слот должен быть 0..9.");
        ushort baseAddr = (ushort)(Reg.M0_BASE + slot * Reg.M_STRIDE);

        await WithMasterAsync(master =>
            master.WriteMultipleRegistersAsync(_cfg.SlaveId, (ushort)(baseAddr + Reg.M_V_SET_OFF), new ushort[]
            {
                VToReg(volts), IToReg(amps)
            })
        );
    }
}
