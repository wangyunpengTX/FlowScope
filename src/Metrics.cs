using System;
using System.Collections.Generic;
using System.Text;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace FlowScope {
internal sealed class Usage {
    public readonly Identity Who;
    // 索引顺序为磁盘读、磁盘写、网络接收、网络发送，写库与 CSV 使用相同顺序。
    public readonly long[] Bytes = new long[4];
    public int Kind; // 0 process, 1 physical file, 2 network endpoint
    public string Target="";
    public long CpuTicks,Ops,IoUs,IoMax,IoWhen,Frames,FrameUs,FrameMax,FrameWhen,Slow;
    public Usage(Identity who) { Who=who; }
    public long Total { get {return Bytes[0]+Bytes[1]+Bytes[2]+Bytes[3];} }
    public double Latency { get {return Ops==0 ? 0 : (double)IoUs/1000/Ops;} }
    public double FrameMs { get {return Frames==0 ? 0 : (double)FrameUs/1000/Frames;} }
    public double Fps { get {return FrameUs==0 ? 0 : Frames*1000000.0/FrameUs;} }
    // 聚合时累加分子和分母，避免低样本周期扭曲平均值。峰值和发生时间始终成对更新。
    public void Add(Usage row) {
        for(int i=0;i<4;i++) Bytes[i]+=row.Bytes[i];
        CpuTicks+=row.CpuTicks; Ops+=row.Ops; IoUs+=row.IoUs;
        if(row.IoMax>IoMax) { IoMax=row.IoMax; IoWhen=row.IoWhen; }
        Frames+=row.Frames; FrameUs+=row.FrameUs; Slow+=row.Slow;
        if(row.FrameMax>FrameMax) { FrameMax=row.FrameMax; FrameWhen=row.FrameWhen; }
    }
    // us 为负表示本次没有有效延迟。网络事件也走这里，不能把它们算进磁盘操作数。
    public void Record(int kind,uint size,long us,long at) {
        Bytes[kind]+=size;
        if(us<0) return;
        Ops++; IoUs+=us;
        if(us>IoMax){ IoMax=us; IoWhen=at; }
    }
    public void Present(long us,long at) {
        Frames++; FrameUs+=us;
        if(us>33333) Slow++;
        if(us>FrameMax) {FrameMax=us; FrameWhen=at;}
    }
    public void ClearFrames() {Frames=FrameUs=FrameMax=FrameWhen=Slow=0;}
}

// Aggregate in memory. Details are always a partition of the corresponding byte totals.
internal sealed class Bucket {
    readonly Dictionary<Identity,Usage> rows=new Dictionary<Identity,Usage>();
    readonly Dictionary<Identity,Dictionary<string,Usage>> targets=new Dictionary<Identity,Dictionary<string,Usage>>();
    readonly Dictionary<Identity,Dictionary<ulong,Usage>> chains=new Dictionary<Identity,Dictionary<ulong,Usage>>();
    int targetCount;
    const int Cap=16384;
    public const string OtherFile="（其他文件 · 已汇总）",OtherNet="（其他对端 · 已汇总）";
    public Usage Get(Identity who) {
        Usage u;
        if(!rows.TryGetValue(who,out u)) rows[who]=u=new Usage(who);
        return u;
    }
    // 先写进程汇总。仅汇总模式下 name 为 null，直接跳过包含路径或地址的明细字典。
    public void Record(Identity who,int idx,uint size,long us,long at,string name) {
        Get(who).Record(idx,size,us,at);
        if(name==null) return;
        Dictionary<string,Usage> dict;
        if(!targets.TryGetValue(who,out dict)) targets[who]=dict=new Dictionary<string,Usage>(StringComparer.Ordinal);
        Usage part;
        if(!dict.TryGetValue(name,out part)) {
            if(targetCount>=Cap) name=idx<2?OtherFile:OtherNet;
            if(!dict.TryGetValue(name,out part)) {
                targetCount++;
                dict[name]=part=new Usage(who){ Kind=idx<2?1:2,Target=name };
            }
        }
        part.Record(idx,size,us,at);
    }
    public void Present(Identity who,ulong chain,long us,long at) {
        Dictionary<ulong,Usage> swaps;
        if(!chains.TryGetValue(who,out swaps)) chains[who]=swaps=new Dictionary<ulong,Usage>();
        Usage u;
        if(!swaps.TryGetValue(chain,out u)) {
            if(swaps.Count>=128) return;
            swaps[chain]=u=new Usage(who);
        }
        u.Present(us,at);
    }
    // 每个进程只采用本周期内间隔数最多的交换链，避免把多个窗口的频率相加。
    // 按字节数分别选文件和对端前 128 项，超额项合并回各自进程，保留字节总数。
    public List<Usage> Finish(out List<Usage> details) {
        foreach(var kv in chains) {
            Usage best=null;
            foreach(Usage u in kv.Value.Values) if(best==null || u.Frames>best.Frames) best=u;
            if(best!=null) Get(kv.Key).Add(best);
        }
        details=new List<Usage>();
        List<Usage> all=new List<Usage>();
        foreach(var map in targets.Values) all.AddRange(map.Values);
        all.Sort((a,b)=>b.Total.CompareTo(a.Total));
        int[] left={0,128,128};
        var extra=new[]{null,new Dictionary<Identity,Usage>(),new Dictionary<Identity,Usage>()};
        foreach(Usage u in all) {
            int k=u.Kind;
            if(u.Target!=OtherFile && u.Target!=OtherNet && (left[k]-- > 0)) details.Add(u);
            else {
                Usage sum;
                if(!extra[k].TryGetValue(u.Who,out sum)) {
                    extra[k][u.Who]=sum=new Usage(u.Who){Kind=k,Target=k==1?OtherFile:OtherNet};
                    details.Add(sum);
                }
                sum.Add(u);
            }
        }
        return new List<Usage>(rows.Values);
    }
}

// 文件对象是短期有效的内核标识。名称缓存会在关闭、改名、丢失事件或容量耗尽时失效。
internal sealed class FileNames {
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern uint QueryDosDevice(string drive,StringBuilder target,int length);
    readonly Dictionary<ulong,string> names=new Dictionary<ulong,string>();
    readonly Dictionary<string,string> drives=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    public FileNames() {
        foreach(string drive in Environment.GetLogicalDrives()) {
            StringBuilder buf=new StringBuilder(2048);
            string d=drive.Substring(0,2);
            if(QueryDosDevice(d,buf,buf.Capacity)!=0) drives[buf.ToString()]=d;
        }
    }
    public static unsafe ulong Ptr(byte* p,int width) {return width==8?*(ulong*)p:*(uint*)p;}
    public unsafe void Notice(byte* p,int n,int op,int version,int width) {
        int pos=0,offset=width;
        // FileKey is shared across handles. Associate unlabelled open objects on read/write.
        if(op==67 || op==68) {
            int obj=8+(version<=2?2:1)*width;
            if(n<obj+2*width) return;
            ulong handle=Ptr(p+obj,width),fileKey=Ptr(p+obj+width,width);
            string pathForKey;
            if(handle!=0 && fileKey!=0 && !names.ContainsKey(handle) && names.TryGetValue(fileKey,out pathForKey) && names.Count<65536)
                names[handle]=pathForKey;
            return;
        }
        if(op==64 || op==66 || op==71) {
            pos=version<=2?width*2:width;
            offset=version<=2?3*width+12:2*width+16;
        } else if(op!=0 && op!=32 && op!=35) return;
        if(n<pos+width) return;
        ulong key=Ptr(p+pos,width);
        if(key==0) return;
        if(op==35 || op==66 || op==71) { names.Remove(key); return; }
        if(n<=offset+2) { names.Remove(key); return; }
        int count=0, length=Math.Min((n-offset)/2,2048);
        char* start=(char*)(p+offset);
        while(count<length && start[count]!=0) count++;
        if(count==0) {names.Remove(key); return;}
        string path=new string(start,0,count);
        if(path.StartsWith(@"\Device\",StringComparison.OrdinalIgnoreCase)) {
            int i=path.IndexOf('\\',8);
            string root;
            if(i>0 && drives.TryGetValue(path.Substring(0,i),out root)) path=root+path.Substring(i);
        } else if(path.StartsWith(@"\??\",StringComparison.Ordinal)) path=path.Substring(4);
        if(count==2048) path+="…";
        if(names.Count>=65536) names.Clear();
        names[key]=path;
    }
    public string Lookup(ulong key) {
        string path;
        return names.TryGetValue(key,out path)?path:"（路径未解析）";
    }
    public void Clear() {names.Clear();}
}

// Cache endpoint strings per address/port to avoid formatting every packet.
internal struct Peer : IEquatable<Peer> {
    ulong a,b;
    int port;
    bool udp,v6;
    public override int GetHashCode() {return a.GetHashCode()^(b.GetHashCode()*31)^port^(udp?65536:0)^(v6?131072:0);}
    public bool Equals(Peer y) {return a==y.a && b==y.b && port==y.port && udp==y.udp && v6==y.v6;}
    public override bool Equals(object obj) {return obj is Peer && Equals((Peer)obj);}
    // 载荷先放目的地址、源地址，再放目的端口、源端口。接收时取源，发送时取目的。
    // 端口使用网络字节序。只解析地址和端口，不读取包内容或执行名称查询。
    public unsafe static string Parse(Dictionary<Peer,string> cache,byte* p,int n,bool udp,bool v6,bool rx) {
        int len=v6?16:4;
        if(n<8+2*len+4) return "（对端未解析）";
        byte* address=p+8+(rx?len:0);
        byte* port=p+8+len*2+(rx?2:0);
        Peer k=new Peer {a=v6?*(ulong*)address:*(uint*)address,b=v6?*(ulong*)(address+8):0,
            port=port[0]*256+port[1],udp=udp,v6=v6};
        string label;
        if(!cache.TryGetValue(k,out label)) {
            byte[] buf=new byte[len];
            for(int i=0;i<len;i++) buf[i]=address[i];
            string s=new IPAddress(buf).ToString();
            label=(udp?"UDP  ":"TCP  ")+(v6?"["+s+"]":s)+":"+k.port;
            if(cache.Count>=16384) cache.Clear();
            cache[k]=label;
        }
        return label;
    }
}

// One process snapshot per tick, without opening individual processes. x64 SYSTEM_PROCESS_INFORMATION.
internal sealed class CpuSampler {
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int c,IntPtr buf,int length,out int needed);
    struct Value {public long Born,Ticks;}
    Dictionary<int,Value> prev=new Dictionary<int,Value>(),next=new Dictionary<int,Value>();
    byte[] buffer=new byte[2097152];
    // 以 PID 和进程创建时刻共同判断快照是否连续。内核态与用户态时间单位均为 100 ns。
    // 新进程需要两次有效采样才有差值。不会把启动前累计的 CPU 时间计入当前周期。
    public unsafe bool Read(Meter meter) {
        int needed;
        for(int attempt=0;attempt<5;attempt++) {
            fixed(byte* ptr=buffer) {
                int status=NtQuerySystemInformation(5,(IntPtr)ptr,buffer.Length,out needed);
                if(status==unchecked((int)0xc0000004)) {
                    if(needed<0 || needed>64*1024*1024) return false;
                    buffer=new byte[Math.Max(needed+65536,buffer.Length+262144)]; continue;
                }
                if(status!=0 || needed>buffer.Length) return false;
                next.Clear();
                int off=0;
                while(off<=needed-88) {
                    byte* p=ptr+off;
                    int pid=*(int*)(p+80);
                    if(pid>0) next[pid]=new Value {Born=*(long*)(p+32),Ticks=*(long*)(p+40)+*(long*)(p+48)};
                    int bytes=*(int*)p;
                    if(bytes==0) break;
                    if(bytes<88 || bytes>needed-off) return false;
                    off+=bytes;
                }
                if(next.Count==0) return false;
                foreach(var kv in next) {
                    Value old;
                    if(!prev.TryGetValue(kv.Key,out old) || old.Born!=kv.Value.Born) continue;
                    long delta=kv.Value.Ticks-old.Ticks;
                    if(delta>0) meter.Cpu(kv.Key,delta);
                }
                var swap=prev;prev=next;next=swap;
                return true;
            }
        }
        return false;
    }
}

internal sealed class FrameSample {
    public Identity Who;
    public long When,Us;
    public int Stream;
}
internal sealed class PresentClock {
    internal sealed class Chain {
        public int Id;
        public long Time;
    }
    readonly Dictionary<Identity,Dictionary<ulong,Chain>> last=new Dictionary<Identity,Dictionary<ulong,Chain>>();
    readonly Queue<FrameSample> recent=new Queue<FrameSample>();
    int counter;
    public void End(Identity who) {last.Remove(who);}
    public void Reset() {last.Clear();}
    public FrameSample[] Recent() {lock(recent) return recent.ToArray();}
    // 时间戳为 UTC FILETIME。首次提交只建立基线，忽略逆序事件，超过 5 秒的间断会重置基线。
    public void Event(Identity who,ulong pointer,long stamp,Bucket live,Bucket interval) {
        Dictionary<ulong,Chain> dict;
        if(!last.TryGetValue(who,out dict)) {
            if(last.Count>=2048) last.Clear();
            last[who]=dict=new Dictionary<ulong,Chain>();
        }
        Chain chain;
        if(!dict.TryGetValue(pointer,out chain)) {
            if(dict.Count>=128) dict.Clear();
            dict[pointer]=chain=new Chain {Id=++counter};
        }
        long dt=stamp-chain.Time;
        if(dt<=0) return;
        chain.Time=stamp;
        if(dt>50000000) return;
        long us=Math.Max(1,dt/10);
        live.Present(who,pointer,us,stamp);
        interval.Present(who,pointer,us,stamp);
        lock(recent) {
            recent.Enqueue(new FrameSample{Who=who,When=stamp,Us=us,Stream=chain.Id});
            // 逐帧队列同时受全机样本数和时间跨度限制。持久化层只保存每个周期的帧统计。
            while(recent.Count>60000 || recent.Peek().When<stamp-1200000000L) recent.Dequeue();
        }
    }
}
}
