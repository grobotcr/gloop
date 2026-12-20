using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace GLoop.Core.Mdns;

// Use the system Bonjour responder on Windows so discovery and advertisements
// share its multicast socket and interface selection.
internal sealed class WindowsBonjour : IDisposable
{
    private const string Type = "_apple-midi._udp";
    private const string Dll = "dnssd.dll";
    private const UnmanagedType Utf8 = UnmanagedType.LPUTF8Str;
    private delegate void BrowseReply(IntPtr service, uint flags, uint index, int error,
        [MarshalAs(Utf8)] string name, [MarshalAs(Utf8)] string type, [MarshalAs(Utf8)] string domain, IntPtr context);
    private delegate void ResolveReply(IntPtr service, uint flags, uint index, int error,
        [MarshalAs(Utf8)] string fullName, [MarshalAs(Utf8)] string host, ushort port, ushort txtLength, IntPtr txt, IntPtr context);

    [DllImport(Dll)] private static extern int DNSServiceBrowse(out IntPtr service, uint flags, uint index, [MarshalAs(Utf8)] string type, [MarshalAs(Utf8)] string domain, BrowseReply reply, IntPtr context);
    [DllImport(Dll)] private static extern int DNSServiceResolve(out IntPtr service, uint flags, uint index, [MarshalAs(Utf8)] string name, [MarshalAs(Utf8)] string type, [MarshalAs(Utf8)] string domain, ResolveReply reply, IntPtr context);
    [DllImport(Dll)] private static extern int DNSServiceRegister(out IntPtr service, uint flags, uint index, [MarshalAs(Utf8)] string name, [MarshalAs(Utf8)] string type, IntPtr domain, IntPtr host, ushort port, ushort txtLength, IntPtr txt, IntPtr reply, IntPtr context);
    [DllImport(Dll)] private static extern int DNSServiceRefSockFD(IntPtr service);
    [DllImport(Dll)] private static extern int DNSServiceProcessResult(IntPtr service);
    [DllImport(Dll)] private static extern void DNSServiceRefDeallocate(IntPtr service);

    private readonly Action<DiscoveredSession> found;
    private readonly Action<string> lost;
    private readonly Action<string> log;
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<string, IntPtr> ads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string,uint), CancellationTokenSource> peers = new();
    private readonly object gate = new();
    private readonly BrowseReply browseReply;
    public WindowsBonjour(Action<DiscoveredSession> found, Action<string> lost, Action<string> log)
    {
        this.found = found; this.lost = lost; this.log = log;
        browseReply = OnBrowse;
    }
    public bool Start()
    {
        try {
            if (DNSServiceBrowse(out var service, 0, 0, Type, "local.", browseReply, IntPtr.Zero) != 0) return false;
            _ = Task.Run(() => Pump(service, stop.Token, () => false, browseReply));
            return true;
        } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }
    private void Pump(IntPtr service, CancellationToken token, Func<bool> done, Delegate callback)
    {
        try {
            using var handle = new SafeSocketHandle((IntPtr)DNSServiceRefSockFD(service), ownsHandle: false);
            using var socket = new Socket(handle);
            while (!token.IsCancellationRequested && !done()) {
                if (socket.Poll(250000, SelectMode.SelectRead) && DNSServiceProcessResult(service) != 0) break;
            }
        } catch (Exception ex) { if (!token.IsCancellationRequested) log("Bonjour: " + ex.Message); }
        finally { DNSServiceRefDeallocate(service); GC.KeepAlive(callback); }
    }
    private void OnBrowse(IntPtr service, uint flags, uint index, int error, string name, string type, string domain, IntPtr context)
    {
        if(error != 0 || stop.IsCancellationRequested) return;
        lock(gate) {
            if (peers.Remove((name,index), out var previous)) previous.Cancel();
            if ((flags & 2) == 0) {
                if (!peers.Keys.Any(k => k.Item1.Equals(name, StringComparison.OrdinalIgnoreCase))) lost(name);
                return;
            }
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            peers[(name,index)] = cancel;
            _ = Task.Run(() => Resolve(name,type,domain,index,cancel.Token));
        }
    }
    private async Task Resolve(string name,string type,string domain,uint index,CancellationToken token)
    {
        try {
            string? host = null;
            int port = 0;
            bool done = false;
            ResolveReply reply = (_,_,_,e,_,h,p,_,_,_) => {
                if(e == 0) {host=h.TrimEnd('.');port=(ushort)IPAddress.NetworkToHostOrder((short)p);}
                done=true;
            };
            if(DNSServiceResolve(out var service,0,index,name,type,domain,reply,IntPtr.Zero)!=0) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            Pump(service,timeout.Token,()=>done,reply);
            if(host is null || token.IsCancellationRequested) return;
            var ips = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, token);
            lock(gate) {
                if(ips.Length > 0 && !token.IsCancellationRequested) found(new DiscoveredSession(name,host,port,ips));
            }
        } catch(OperationCanceledException) {} catch(Exception ex) { log("Bonjour: "+ex.Message); }
    }
    public void Advertise(string name,int port)
    {
        Unadvertise(name);
        var error=DNSServiceRegister(out var service,0,0,name,Type,IntPtr.Zero,IntPtr.Zero,(ushort)IPAddress.HostToNetworkOrder((short)port),0,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
        if(error==0) ads[name]=service; else log($"Bonjour: {name} ({error})");
    }
    public void Unadvertise(string name) { if(ads.Remove(name,out var service)) DNSServiceRefDeallocate(service); }
    public void Dispose()
    {
        stop.Cancel();
        foreach(var service in ads.Values) DNSServiceRefDeallocate(service);
        ads.Clear();
    }
}
