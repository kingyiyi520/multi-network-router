using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Windows.Networking.Connectivity;

namespace SplitWifi {
  public sealed class HotspotAddress {
    public readonly string Address, LocalAddress, Source;
    public HotspotAddress(string address, string localAddress, string source) {
      Address=address;
      LocalAddress=localAddress;
      Source=source;
    }
  }

  internal sealed class LocalIpv4 {
    public readonly IPAddress Address, Mask;
    public LocalIpv4(IPAddress address, IPAddress mask) {
      Address=address;
      Mask=mask;
    }
  }

  internal sealed class DefaultRoute {
    public readonly IPAddress Gateway;
    public readonly int InterfaceIndex;
    public readonly uint Metric;
    public DefaultRoute(IPAddress gateway, int interfaceIndex, uint metric) {
      Gateway=gateway;
      InterfaceIndex=interfaceIndex;
      Metric=metric;
    }
  }

  internal sealed class ActiveWifi {
    public readonly string Ssid, Profile;
    public ActiveWifi(string ssid, string profile) {
      Ssid=ssid;
      Profile=profile;
    }

    public bool Matches(string expected, string windowsName) {
      if (expected==Ssid || expected==Profile) return true;
      if (expected!=windowsName || !expected.StartsWith(Ssid+" ",StringComparison.Ordinal)) return false;
      // Windows can append a number to the display name of a familiar network.
      return expected.Substring(Ssid.Length+1).All(c=>c>='0' && c<='9') && expected.Length>Ssid.Length+1;
    }
  }

  internal static class NetworkDiscovery {
    internal static Dictionary<Guid,ActiveWifi> ReadActiveWifi() {
      var networks=new Dictionary<Guid,ActiveWifi>();
      var ambiguous=new HashSet<Guid>();
      try {
        foreach (var profile in NetworkInformation.GetConnectionProfiles()) {
          try {
            if (!profile.IsWlanConnectionProfile || profile.NetworkAdapter==null) continue;
            var details=profile.WlanConnectionProfileDetails;
            string ssid=details==null?"":details.GetConnectedSsid();
            // Saved and disconnected profiles also appear in this API.
            if (String.IsNullOrEmpty(ssid)) continue;
            Guid id=profile.NetworkAdapter.NetworkAdapterId;
            ActiveWifi existing;
            if (networks.TryGetValue(id,out existing) && existing.Ssid!=ssid) ambiguous.Add(id);
            networks[id]=new ActiveWifi(ssid,profile.ProfileName);
          } catch (COMException) {}
          catch (UnauthorizedAccessException) {}
        }
      } catch (COMException) {}
      catch (UnauthorizedAccessException) {}
      foreach (Guid id in ambiguous) networks.Remove(id);
      return networks;
    }

    [DllImport("iphlpapi.dll")]
    static extern int GetIpForwardTable(IntPtr buffer,ref int size,bool sorted);

    internal static List<DefaultRoute> ReadDefaultRoutes() {
      var result=new List<DefaultRoute>();
      const int rowBytes=56;
      const int insufficientBuffer=122;
      int size=0;
      GetIpForwardTable(IntPtr.Zero,ref size,false);
      for (int attempt=0;attempt<3 && size>=4 && size<=4*1024*1024;attempt++) {
        int capacity=size;
        IntPtr buffer=Marshal.AllocHGlobal(capacity);
        try {
          int status=GetIpForwardTable(buffer,ref size,false);
          if (status==insufficientBuffer) continue;
          if (status!=0) return result;
          int rows=Math.Min(Marshal.ReadInt32(buffer),(capacity-4)/rowBytes);
          for (int i=0;i<rows;i++) {
            IntPtr row=IntPtr.Add(buffer,4+rowBytes*i);
            if (Marshal.ReadInt32(row,0)!=0 || Marshal.ReadInt32(row,4)!=0) continue;
            var gateway=new IPAddress(unchecked((uint)Marshal.ReadInt32(row,12)));
            int index=Marshal.ReadInt32(row,16);
            uint metric=unchecked((uint)Marshal.ReadInt32(row,36));
            result.Add(new DefaultRoute(gateway,index,metric));
          }
          break;
        } finally { Marshal.FreeHGlobal(buffer); }
      }
      return result;
    }

    internal static bool OnSubnet(IPAddress local, IPAddress remote, IPAddress mask) {
      if (mask==null || remote==null || remote.AddressFamily!=AddressFamily.InterNetwork) return false;
      byte[] a=local.GetAddressBytes(), b=remote.GetAddressBytes(), prefix=mask.GetAddressBytes();
      for (int i=0;i<4;i++) if ((a[i]&prefix[i])!=(b[i]&prefix[i])) return false;
      return true;
    }

    static bool PrivateHost(IPAddress address) {
      if (address==null || address.AddressFamily!=AddressFamily.InterNetwork) return false;
      var bytes=address.GetAddressBytes();
      return bytes[0]==10 || (bytes[0]==172&&bytes[1]>=16&&bytes[1]<=31) || (bytes[0]==192&&bytes[1]==168);
    }

    internal static List<HotspotAddress> Candidates(int index, List<LocalIpv4> local, IEnumerable<DefaultRoute> routes,
        IEnumerable<IPAddress> gateways, IEnumerable<IPAddress> dhcpServers) {
      var results=new List<HotspotAddress>();
      var seen=new HashSet<IPAddress>();
      var hops=routes.Where(r=>r.InterfaceIndex==index).OrderBy(r=>r.Metric).Select(r=>r.Gateway);
      foreach (var origin in new[] {
          new { Addresses=hops, Name="IPv4 默认路由" },
          new { Addresses=gateways, Name="网卡网关" },
          new { Addresses=dhcpServers, Name="DHCP 服务器" }
        }) {
        foreach (var endpoint in origin.Addresses) {
          if (results.Count==4) return results;
          if (!PrivateHost(endpoint) || local.Any(a=>a.Address.Equals(endpoint)) || !seen.Add(endpoint)) continue;
          var source=local.FirstOrDefault(a=>OnSubnet(a.Address,endpoint,a.Mask));
          if (source!=null) results.Add(new HotspotAddress(endpoint.ToString(),source.Address.ToString(),origin.Name));
        }
      }
      return results;
    }
  }
}
