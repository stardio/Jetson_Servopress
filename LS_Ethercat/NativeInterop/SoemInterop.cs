using System.Runtime.InteropServices;

namespace LS_Ethercat.NativeInterop;

public enum EcState : ushort
{
    EC_STATE_NONE = 0,
    EC_STATE_INIT = 1,
    EC_STATE_PRE_OP = 2,
    EC_STATE_SAFE_OP = 4,
    EC_STATE_OPERATIONAL = 8
}

public static class SoemInterop
{
    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_init(string ifname);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ec_close();

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_config_init(byte usetable);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_config_map(byte[] pIOmap);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ec_configdc();

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_statecheck(ushort slave, ushort reqstate, int timeout);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_writestate(ushort slave);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_readstate();

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_slave_state(ushort slave);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ec_slave_set_state(ushort slave, ushort state);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_send_processdata();

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_receive_processdata(int timeout);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_SDOread(ushort slave, ushort index, byte subindex, byte CA, ref int psize, byte[] p, int timeout);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_SDOwrite(ushort slave, ushort index, byte subindex, byte CA, int psize, byte[] p, int timeout);

    [DllImport("soem.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ec_FPRD(ushort configadr, ushort ADO, ushort length, byte[] data, int timeout);
}