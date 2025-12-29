using System.Runtime.InteropServices;
using System.Text;

namespace LS_Ethercat.NativeInterop;

[StructLayout(LayoutKind.Sequential)]
public struct PcapIf
{
    public IntPtr next;
    public IntPtr name;
    public IntPtr description;
    public IntPtr addresses;
    public uint flags;
}

public class NetworkAdapter
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
}

public static class NpcapInterop
{
    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int pcap_findalldevs(ref IntPtr alldevs, StringBuilder errbuf);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void pcap_freealldevs(IntPtr alldevs);

    public static List<NetworkAdapter> GetNetworkAdapters()
    {
        var list = new List<NetworkAdapter>();
        IntPtr alldevs = IntPtr.Zero;
        try
        {
            if (pcap_findalldevs(ref alldevs, new StringBuilder(256)) == -1)
                return list;

            IntPtr curr = alldevs;
            int idx = 0;
            while (curr != IntPtr.Zero)
            {
                var dev = Marshal.PtrToStructure<PcapIf>(curr);
                list.Add(new NetworkAdapter
                {
                    Index = idx++,
                    Name = Marshal.PtrToStringAnsi(dev.name) ?? "",
                    Description = Marshal.PtrToStringAnsi(dev.description) ?? ""
                });
                curr = dev.next;
            }
        }
        finally
        {
            if (alldevs != IntPtr.Zero) pcap_freealldevs(alldevs);
        }
        return list;
    }
}