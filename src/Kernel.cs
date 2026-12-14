using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FlowScope {
// Key 区分不同生命周期的进程。PID 在进程退出后可以被系统复用。
internal sealed class Identity {
    public readonly int Pid;
    public readonly string Name;
    public readonly string Key;
    public Identity(int pid, string name, string key = null) {
        Pid = pid;
        Name = String.IsNullOrEmpty(name) ? (pid == 4 ? "System" : "未知进程") : name;
        Key = key ?? Guid.NewGuid().ToString("N");
    }
}
internal sealed class Meter {
    static readonly Guid Disk = new Guid("3d6fa8d4-fe05-11d0-9dda-00c04fd7ba7c");
    static readonly Guid Tcp = new Guid("9a280ac0-c8e0-11d1-84e2-00c04fb998a2");
    static readonly Guid Udp = new Guid("bf3a50c5-a9c9-4988-a005-2df0b7c80f80");
    static readonly Guid Proc = new Guid("3d6fa8d0-fe05-11d0-9dda-00c04fd7ba7c");
    static readonly Guid Thr = new Guid("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c");

    static readonly Guid Files = new Guid("90cbdc39-4a3e-11d1-84f4-0000f80464e3");
    internal static readonly Guid Dxgi = new Guid("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9");
    internal static readonly Guid D3D9 = new Guid("783aca0a-790e-4d7f-8451-aa850511c6b9");
    readonly FileNames files=new FileNames();
    readonly Dictionary<Peer,string> peers=new Dictionary<Peer,string>();
    public readonly PresentClock Presents=new PresentClock();
    public bool Private;
    public volatile bool ResetMaps;
    // Process identities are shared with the CPU sampler. Other lookups belong to ProcessTrace.
    readonly Dictionary<int,Identity> procs = new Dictionary<int,Identity>();
    readonly Dictionary<int,int> threads = new Dictionary<int,int>();
    readonly Identity unknown = new Identity(-1,"未归属");
    readonly object gate = new object();
    Bucket interval=new Bucket(),live=new Bucket();
    public long Bad;

    // 先建立采集开始前已经存在的线程映射。枚举期间进程可能退出或拒绝访问。
    public void Seed() {
        foreach(Process p in Process.GetProcesses()) using(p) {
            try {
                int id = p.Id;
                procs[id]=new Identity(id,p.ProcessName);
                foreach(ProcessThread t in p.Threads) using(t) threads[t.Id]=id;
            } catch(InvalidOperationException) {} catch(Win32Exception) {}
        }
    }

    public List<Usage> Take(bool forDisplay) {
        List<Usage> ignored;
        return Take(forDisplay,out ignored);
    }
    // 锁内只交换当前统计桶。排序和合并在锁外进行，让 ETW 线程能立即处理后续事件。
    public List<Usage> Take(bool forDisplay,out List<Usage> details) {
        Bucket batch;
        lock(gate) {
            if(forDisplay) { batch=live; live=new Bucket(); }
            else { batch=interval; interval=new Bucket(); }
        }
        return batch.Finish(out details);
    }
    public void Cpu(int pid,long delta) {
        lock(gate) {
            Identity who;
            if(!procs.TryGetValue(pid,out who)) return;
            live.Get(who).CpuTicks+=delta;
            interval.Get(who).CpuTicks+=delta;
        }
    }
    Identity Find(int pid) {
        Identity who;
        if(pid<=0) return unknown;
        if(!procs.TryGetValue(pid,out who)) procs[pid]=who=new Identity(pid,null);
        return who;
    }
    // Classic Process V2+ has a variable-length WBEM SID followed by the image name.
    static unsafe string Image(byte* p,int n,int v,int ptr) {
        int i = v>=4 ? 20+2*ptr : v==3 ? 16+2*ptr : 16+ptr;
        if(i+4>n) return null;
        if(*(uint*)(p+i)==0) i+=4;
        else {
            i+=2*ptr;
            if(i+8>n || p[i]!=1 || p[i+1]>15) return null;
            i+=8+p[i+1]*4;
        }
        int j=i;
        while(j<n && j-i<1024 && p[j]!=0) j++;
        if(j>=n || j==i || p[j]!=0) return null;
        string s=Encoding.UTF8.GetString(p+i,j-i);
        s=s.Substring(s.LastIndexOf('\\')+1);
        return s.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) ? s.Substring(0,s.Length-4) : s;
    }

    // EVENT_RECORD 的内存仅在回调期间有效。跨线程传递的内容必须复制为托管值。
    public unsafe void Receive(IntPtr address) {
        try {
            byte* e=(byte*)address;
            Guid provider=*(Guid*)(e+24);
            int op=e[45], v=e[42], n=*(ushort*)(e+86);
            // 消费者固定为 x64，但事件的指针宽度由 EVENT_HEADER_FLAG_32_BIT_HEADER 决定。
            int ptr=(e[4]&0x20)!=0 ? 4 : 8;
            byte* p=*(byte**)(e+96);
            if(p==null) return;
            // 丢失创建或关闭事件可能留下旧路径，也可能把两个不连续的 Present 当成同一帧。
            if(ResetMaps) {ResetMaps=false; files.Clear(); Presents.Reset();}
            long at=*(long*)(e+16);
            if(provider==Files) { if(!Private) files.Notice(p,n,op,v,ptr); return; }
            // 只处理提交起点。DXGI 42/55 分别是普通提交和多平面覆盖提交，D3D9 使用 1。
            // 排除 DXGI_PRESENT_TEST，避免仅探测显示状态的调用影响帧率。
            if(provider==Dxgi || provider==D3D9) {
                int id=*(ushort*)(e+40);
                if(provider==Dxgi ? (id!=42 && id!=55) : id!=1) return;
                if(n<ptr+4 || (provider==Dxgi && (*(uint*)(p+ptr)&1)!=0)) return;
                int process=*(int*)(e+12);
                if(process<=0) return;
                ulong token=FileNames.Ptr(p,ptr);
                if(provider==D3D9) token^=0x8000000000000000UL;
                lock(gate) Presents.Event(Find(process),token,at,live,interval);
                return;
            }
            int pid,kind;
            string target=null;
            long us=-1;
            uint count;
            // Start / DCStart 建立 TID → PID 映射。结束事件只能移除仍属于本进程的映射。
            if(provider==Thr) {
                if(n<8 || v<1 || op<1 || op>4) return;
                pid=*(int*)p;
                int tid=*(int*)(p+4);
                if(op==1 || op==3) threads[tid]=pid;
                else {
                    int owner;
                    if(threads.TryGetValue(tid,out owner) && owner==pid) threads.Remove(tid);
                }
                return;
            }
            if(provider==Proc) {
                if(n<ptr+4 || v<2 || op<1 || op>4) return;
                pid=*(int*)(p+ptr);
                lock(gate) {
                    Identity old;
                    if(op==2 || op==4 || op==1) {
                        if(procs.TryGetValue(pid,out old)) Presents.End(old);
                        procs.Remove(pid);
                    }
                    if((op==1 || op==3) && !procs.ContainsKey(pid)) procs[pid]=new Identity(pid,Image(p,n,v,ptr));
                }
                return;
            }
            if(provider==Disk) {
                if(op!=10 && op!=11) return;
                if(n<12 || v<2) { Interlocked.Increment(ref Bad); return; }
                count=*(uint*)(p+8);
                kind=op-10;
                // FileObject 和 Irp 各占一个指针，随后是 8 字节响应时间。offset 指向 v3 的 IssuingThreadId。
                int offset=32+2*ptr;
                if(n>=offset) {
                    // HighResResponseTime 是 QPC 计数差，按本机频率换算为微秒。无法计时的操作仍计入字节数。
                    long qpc=*(long*)(p+offset-8);
                    if(qpc>=0 && qpc<Stopwatch.Frequency*86400L)
                        us=(long)Math.Round(qpc*1000000.0/Stopwatch.Frequency);
                }
                if(!Private) target=files.Lookup(n>=24+ptr?FileNames.Ptr(p+24,ptr):0);
                int tid=(v>=3 && n>=offset+4) ? *(int*)(p+offset) : *(int*)(e+8);
                // The completion context may be unrelated to the issuing process.
                if(!threads.TryGetValue(tid,out pid)) pid=-1;
            } else if(provider==Tcp || provider==Udp) {
                if(op!=10 && op!=11 && op!=26 && op!=27) return;
                if(n<8 || v<1) { Interlocked.Increment(ref Bad); return; }
                pid=*(int*)p;
                count=*(uint*)(p+4);
                // IPv4 的 10/11 和 IPv6 的 26/27 分别代表发送/接收。数组固定先接收后发送。
                kind=op==10 || op==26 ? 3 : 2;
                if(!Private) target=Peer.Parse(peers,p,n,provider==Udp,op>=26,kind==2);
            } else return;
            if(count==0) return;
            Identity who;
            lock(gate) {
                who=Find(pid);
                interval.Record(who,kind,count,us,at,target);
                live.Record(who,kind,count,us,at,target);
            }
        } catch(Exception) { Interlocked.Increment(ref Bad); }
    }
}

// 持有控制会话、消费句柄和回调委托。独立的会话名与 GUID 让两个版本可以并存。
internal sealed class Kernel : IDisposable {
    // Native x64 layouts from evntrace.h and evntcons.h.
    [StructLayout(LayoutKind.Explicit,Size=448)]
    struct LogFile {
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(28)] public uint Mode;
        [FieldOffset(424)] public IntPtr Record;
    }
    [StructLayout(LayoutKind.Explicit,Size=8192)]
    struct Props {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(24)] public Guid Session;
        [FieldOffset(40)] public uint Clock;
        [FieldOffset(44)] public uint Flags;
        [FieldOffset(48)] public uint BufferKB;
        [FieldOffset(52)] public uint Min;
        [FieldOffset(56)] public uint Max;
        [FieldOffset(64)] public uint Mode;
        [FieldOffset(68)] public uint Flush;
        [FieldOffset(72)] public uint Providers;
        [FieldOffset(88)] public uint Lost;
        [FieldOffset(100)] public uint BuffersLost;
        [FieldOffset(116)] public uint NameOffset;
    }
    delegate void Callback(IntPtr e);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)] static extern uint StartTraceW(out ulong handle,string name,ref Props p);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)] static extern uint ControlTraceW(ulong handle,string name,ref Props p,uint code);
    [DllImport("advapi32.dll",SetLastError=true)] static extern ulong OpenTraceW(ref LogFile log);
    [DllImport("advapi32.dll")] static extern uint ProcessTrace(ref ulong h,uint n,IntPtr start,IntPtr end);
    [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong h);

    [DllImport("advapi32.dll")] static extern uint EnableTraceEx2(ulong handle,ref Guid provider,uint code,byte level,ulong any,ulong all,uint timeout,IntPtr opt);
    public string GraphicsWarning;
    // 图形事件启用失败时保留磁盘、网络和 CPU 采集，通过状态栏报告缺失。
    void EnableGraphics(Guid id,string label) {
        uint err=EnableTraceEx2(session,ref id,1,5,2,0,0,IntPtr.Zero);
        if(err!=0) GraphicsWarning+=label+" 未启用 ("+err+") ";
    }
    const string Name="FlowScope.ProcessIO.v2";
    static readonly Guid Id=new Guid("70916b4b-3114-4a47-a6fd-1ad88db3e40c");
    readonly Callback callback;
    readonly Meter meter;
    IntPtr logger;
    ulong session,consumer=UInt64.MaxValue;
    Thread thread;
    volatile bool stopping;
    public volatile string Failure;
    public uint Lost,BuffersLost;
    public Kernel(Meter meter) { this.meter=meter; callback=meter.Receive; }
    static Props Request() {
        return new Props {Size=8192, NameOffset=120};
    }
    uint Begin(out ulong h) {
        Props p=Request();
        p.Session=Id; p.Clock=1; p.Flags=0x20000;
        p.BufferKB=64; p.Min=(uint)Math.Max(64,2*Environment.ProcessorCount);
        p.Max=Math.Max(512u,p.Min*2); p.Flush=1;
        p.Mode=0x02000100; // SYSTEM_LOGGER_MODE | REAL_TIME_MODE
        p.Providers=0x10103; // PROCESS | THREAD | DISK_IO | NETWORK_TCPIP
        if(!meter.Private) p.Providers|=0x06000200; // DISK_FILE_IO + FILE_IO + FILE_IO_INIT
        return StartTraceW(out h,Name,ref p);
    }
    public void Start() {
        if(IntPtr.Size!=8) throw new PlatformNotSupportedException("仅支持 x64");
        ulong h;
        uint err=Begin(out h);
        if(err==183) {
            // Caller owns the global mutex. Recover only our own abandoned ETW session.
            Props q=Request();
            if(ControlTraceW(0,Name,ref q,0)==0 && q.Session==Id) {
                q=Request();
                if(ControlTraceW(0,Name,ref q,1)==0) err=Begin(out h);
            }
        }
        if(err!=0) throw new Win32Exception((int)err,"启动 ETW 失败 ("+err+") "+new Win32Exception((int)err).Message);
        session=h;
        try {
            EnableGraphics(Meter.Dxgi,"DXGI"); EnableGraphics(Meter.D3D9,"D3D9");
            logger=Marshal.StringToHGlobalUni(Name);
            LogFile lf=new LogFile {LoggerName=logger, Mode=0x10000100, Record=Marshal.GetFunctionPointerForDelegate(callback)};
            consumer=OpenTraceW(ref lf);
            if(consumer==UInt64.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            meter.Seed();
            thread=new Thread(Pump) {IsBackground=true,Name="ETW"};
            thread.Start();
        } catch { Dispose(); throw; }
    }
    void Pump() {
        ulong h=consumer;
        uint err=ProcessTrace(ref h,1,IntPtr.Zero,IntPtr.Zero);
        if(!stopping) Failure="ETW 会话已中断 ("+err+")，请重新启动采集。";
    }
    public void Stats() {
        if(session==0) return;
        Props p=Request();
        if(ControlTraceW(session,null,ref p,0)==0) { if(p.Lost!=Lost || p.BuffersLost!=BuffersLost) meter.ResetMaps=true; Lost=p.Lost; BuffersLost=p.BuffersLost; }
    }
    // 先停止生产事件，等待消费者排空，再关闭消费句柄。回调委托必须活到原生调用返回。
    public void Dispose() {
        stopping=true;
        if(session!=0) {
            Props p=Request();
            uint err=ControlTraceW(session,null,ref p,1);
            if(err==0) { Lost=p.Lost; BuffersLost=p.BuffersLost; }
            else if(err!=4201) Failure="停止 ETW 失败 ("+err+")";
            session=0;
        }
        if(consumer!=UInt64.MaxValue) {
            if(thread!=null && thread.IsAlive) thread.Join(3500);
            CloseTrace(consumer);
            if(thread!=null && thread.IsAlive) thread.Join(2000);
            consumer=UInt64.MaxValue;
        }
        if(logger!=IntPtr.Zero) { Marshal.FreeHGlobal(logger); logger=IntPtr.Zero; }
        GC.KeepAlive(callback);
    }
}
}
