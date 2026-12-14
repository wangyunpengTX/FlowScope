using System;
using System.IO;
using System.Collections.Generic;
using System.Text;
namespace FlowScope {
internal static class Tests {
    static void Check(bool ok,string name) {
        if(!ok) throw new Exception(name);
        Console.WriteLine("PASS  "+name);
    }
    // Synthetic x64 EVENT_RECORD backed by caller-owned, pinned memory.
    static unsafe void Send(Meter m,Guid provider,int op,int version,byte[] payload) {
        byte* e=stackalloc byte[112];
        for(int i=0;i<112;i++) e[i]=0;
        *(Guid*)(e+24)=provider;
        e[45]=(byte)op; e[42]=(byte)version; e[4]=64;
        *(ushort*)(e+86)=(ushort)payload.Length;
        fixed(byte* p=payload) { *(byte**)(e+96)=p; m.Receive((IntPtr)e); }
    }
    static void Put(byte[] bytes,int i,int value) { Array.Copy(BitConverter.GetBytes(value),0,bytes,i,4); }
    // 合成载荷同时验证生命周期和字节归属，测试无需创建系统会话或申请管理员权限。
    static List<Usage> Events() {
        Guid proc=new Guid("3d6fa8d0-fe05-11d0-9dda-00c04fd7ba7c");
        Guid thread=new Guid("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c");
        Guid disk=new Guid("3d6fa8d4-fe05-11d0-9dda-00c04fd7ba7c");
        Guid tcp=new Guid("9a280ac0-c8e0-11d1-84e2-00c04fb998a2");
        Guid udp=new Guid("bf3a50c5-a9c9-4988-a005-2df0b7c80f80");
        Meter m=new Meter();
        byte[] p=new byte[128], t=new byte[8], d=new byte[52], n=new byte[48];
        Put(p,8,232); Put(t,0,232); Put(t,4,99); Put(d,48,99); Put(d,8,4096); Put(n,0,232); Put(n,4,1800);
        Array.Copy(Encoding.UTF8.GetBytes("示例.exe"),0,p,40,10);
        Send(m,proc,1,4,p); Send(m,thread,1,3,t);
        Send(m,disk,10,3,d); Send(m,disk,11,3,d); Send(m,disk,11,3,d);
        Send(m,tcp,10,2,n); Send(m,tcp,27,2,n); Send(m,udp,11,2,n); Send(m,udp,26,2,n);
        Send(m,tcp,14,2,n); Send(m,udp,10,2,new byte[2]);
        List<Usage> live=m.Take(true);
        Check(live.Count==1 && live[0].Who.Name=="示例" && live[0].Who.Pid==232,"process identity");
        Check(String.Join(",",live[0].Bytes)=="4096,8192,3600,3600","disk read/write and TCP/UDP IPv4/IPv6");
        Check(m.Bad==1 && m.Take(true).Count==0,"invalid payload and independent live reset");
        Send(m,thread,2,3,t); Send(m,proc,2,4,p); Send(m,disk,10,3,d);
        Send(m,proc,1,4,p); Send(m,tcp,10,2,n);
        List<Usage> rows=m.Take(false);
        Check(rows.Count==3 && rows.Exists(x=>x.Who.Pid==-1 && x.Bytes[0]==4096),"unmapped issuing thread");
        Check(rows.FindAll(x=>x.Who.Pid==232).Count==2,"reused PID kept separate");
        return rows;
    }
    // 使用保留的示例地址、临时数据库和固定边界值，覆盖网络方向、明细清理及帧间隔。
    static void Extra(string file) {
        Guid tcp=new Guid("9a280ac0-c8e0-11d1-84e2-00c04fb998a2");
        Guid udp=new Guid("bf3a50c5-a9c9-4988-a005-2df0b7c80f80");
        Guid disk=new Guid("3d6fa8d4-fe05-11d0-9dda-00c04fd7ba7c");
        Guid names=new Guid("90cbdc39-4a3e-11d1-84f4-0000f80464e3");
        Meter meter=new Meter();
        byte[] n=new byte[48]; Put(n,0,234);Put(n,4,1234);
        n[8]=192;n[9]=0;n[10]=2;n[11]=80;n[12]=10;n[15]=1;n[16]=1;n[17]=187;n[18]=31;n[19]=144;
        Send(meter,tcp,10,2,n);Send(meter,udp,11,2,n);
        Array.Clear(n,8,40);n[8]=32;n[9]=1;n[10]=13;n[11]=184;n[23]=2;n[39]=1;n[40]=0;n[41]=53;n[42]=1;n[43]=187;
        Send(meter,tcp,27,2,n);Send(meter,udp,26,2,n);
        byte[] open=new byte[100];Put(open,8,991);byte[] txt=Encoding.Unicode.GetBytes(@"C:\工作\sample.dat");
        Array.Copy(txt,0,open,32,txt.Length);
        byte[] d=new byte[52];Put(d,24,991);Put(d,8,4096);Put(d,40,(int)(System.Diagnostics.Stopwatch.Frequency/1000));
        Send(meter,names,64,3,open);Send(meter,disk,10,3,d);
        Send(meter,names,66,3,open);Send(meter,disk,11,3,d);
        List<Usage> det,rows=meter.Take(false,out det);
        Check(det.Exists(u=>u.Target=="TCP  192.0.2.80:443" && u.Bytes[3]==1234) && det.Exists(u=>u.Target=="UDP  10.0.0.1:8080" && u.Bytes[2]==1234),"IPv4 peer direction and network byte order");
        Check(det.Exists(u=>u.Target=="UDP  [2001:db8::2]:53") && det.Exists(u=>u.Target=="TCP  [::1]:443"),"IPv6 peers");
        Check(det.Exists(u=>u.Target==@"C:\工作\sample.dat" && u.Bytes[0]==4096 && u.Latency==1.0) && det.Exists(u=>u.Target=="（路径未解析）" && u.Bytes[1]==4096),"file close invalidation and QPC latency");
        Meter safe=new Meter {Private=true};Send(safe,tcp,27,2,n);Send(safe,disk,10,3,d);
        Check(safe.Take(false,out det).Count==2 && det.Count==0,"private mode");
        Bucket bucket=new Bucket();
        Identity id=new Identity(505,"Game");
        for(int i=1;i<=200;i++) bucket.Record(id,0,(uint)i,100,10000,"file"+i);
        rows=bucket.Finish(out det);
        Usage sum=new Usage(null);
        foreach(Usage u in det)sum.Add(u);
        Check(det.Count==129 && sum.Total==20100 && sum.Ops==200 && rows[0].Total==20100,"top 128 and overflow conservation");
        long now=DateTime.UtcNow.ToFileTimeUtc();
        Bucket a=new Bucket(),b=new Bucket();
        PresentClock track=new PresentClock();
        track.Event(id,1,now,a,b);track.Event(id,2,now,a,b);
        track.Event(id,1,now+100000,a,b);track.Event(id,2,now+250000,a,b);
        track.Event(id,1,now+600000,a,b);track.Event(id,1,now+60000000,a,b);
        rows=a.Finish(out det);
        Check(rows[0].Frames==2 && rows[0].Slow==1 && rows[0].FrameMax==50000 && track.Recent().Length==3,"dominant swap chain and pause exclusion");
        Store.ExportFrames(file+".csv",track.Recent(),"505");
        Check(File.ReadAllLines(file+".csv").Length==4,"frame interval export");
        long end=Batch.Now;
        using(Store s=new Store(file,true)) {
            for(int i=0;i<2;i++) {
                Bucket batch=new Bucket();
                batch.Record(id,1,4096,i==0?5500:500,now+i,@"C:\工作\abc,1.dat");
                batch.Record(id,2,8192,-1,0,"TCP  [::1]:443");
                batch.Get(id).CpuTicks=3000000;
                batch.Present(id,1,i==0?9000:61000,now+i);
                rows=batch.Finish(out det);
                s.Save(new Batch {Rows=rows,Details=det,Start=end-120000+i*60000,End=end-60000+i*60000,Capacity=600000000,WithDetails=true},0);
            }
            Batch h=s.History(end-120000,end);
            Check(s.At(end-60000).Rows[0].FrameMax==61000 && s.At(end-60001,1).Rows[0].IoMax==5500 && s.At(end+5000).Count==0,"time bookmark boundaries, detail lookup and gap");
            Usage u=h.Rows[0];
            Check(h.Count==2 && h.Total.CpuTicks==6000000 && h.Capacity==1200000000 && u.Latency==3 && u.IoWhen==now && u.FrameWhen==now+1 && u.FrameMs==35 && u.Slow==1,"weighted history, CPU, peak timestamps");
            s.Export(file+".csv",end-120000,end,"",0,true);
            string[] lines=File.ReadAllLines(file+".csv");
            Check(lines.Length==3 && lines[0].Split(',').Length==24 && lines[1].Split(',').Length==24 && lines[1].Contains(",0.3,0.5,1,5.5,5.5,"),"process CSV and ratio scaling");
            s.Export(file+".csv",end-120000,end,"工作",1);
            Check(File.ReadAllLines(file+".csv").Length==3 && File.ReadAllText(file+".csv").Contains("\"C:\\工作\\abc,1.dat\""),"file CSV and path filter");
            s.Export(file+".csv",end-120000,end,"::1",2);
            Check(File.ReadAllLines(file+".csv").Length==3 && File.ReadAllText(file+".csv").Contains("TCP  [::1]:443"),"peer CSV and IP filter");
            long future=end+8*86400000L;
            s.Save(new Batch {Rows=new List<Usage>(),Start=future-60000,End=future},future-30*86400000L);
            Check(s.History(end-120000,end,1).Rows.Count==0 && s.History(end-120000,end,2).Rows.Count==0 && s.History(end-120000,end).Rows.Count==1,"7-day details and 30-day summaries");
        }
    }
    static void Main() {
        List<Usage> rows=Events();
        string file=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+"测试.sqlite");
        try {
            using(Store s=new Store(file,true)) {
                s.Save(new Batch {Start=0,End=100,Rows=rows},0);
                s.Save(new Batch {Start=100,End=200,Rows=rows,Lost=2,Bad=1},101);
                rows.Add(new Usage(new Identity(9,"=1,\"test\"")));
                s.Save(new Batch {Start=200,End=300,Rows=rows,Buffers=3},0);
                using(Store read=new Store(file,false)) {
                    Batch b=read.History(0,300);
                    Check(b.Count==2 && b.Rows.Count==4 && b.Lost==2 && b.Bad==1 && b.Buffers==3,"retention and health counts");
                    Check(b.Rows.Exists(x=>x.Who.Pid==232 && x.Bytes[1]==16384),"cross-period aggregation");
                    Check(read.History(200,300).Count==1 && read.History(0,100).Count==0,"time boundaries");
                    read.Export(file+".csv",0,300,"232");
                    string[] lines=File.ReadAllLines(file+".csv");
                    Check(lines.Length==5 && lines[1].Contains("示例"),"filtered CSV export");
                    read.Export(file+".csv",0,300,"");
                    Check(File.ReadAllText(file+".csv").Contains("\"'=1,\"\"test\"\"\""),"CSV quoting and formula escaping");
                }
                bool failed=false;
                try { s.Save(new Batch {Start=300,End=400,Rows=new List<Usage>{rows[0],rows[0]}},0); } catch(IOException) { failed=true; }
                Check(failed && s.History(0,500).Count==2,"transaction rollback");
            }
            Extra(file);
        } finally {
            foreach(string suffix in new[]{"","-shm","-wal",".csv"}) if(File.Exists(file+suffix)) File.Delete(file+suffix);
        }
    }
}
}
