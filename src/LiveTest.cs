using System;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Net;
using System.Net.Sockets;

namespace FlowScope {
// 真实测试会启动全机 ETW 会话。仅用测试进程的已知负载验证下限，完成后清理临时数据库。
internal class LiveTest {
    [STAThread] static int Main() {
        string path=AppDomain.CurrentDomain.BaseDirectory;
        string report=Path.Combine(path,"LiveTest.log");
        string file=Path.Combine(path,Guid.NewGuid()+".sqlite");
        try {
            int pid=Process.GetCurrentProcess().Id;
            Recorder r=new Recorder(file);
            r.Start();
            try {
                Thread.Sleep(1500);
                byte[] data=new byte[1024*1024];
                new Random().NextBytes(data);
                using(FileStream f=new FileStream(file+".tmp",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,4096,FileOptions.WriteThrough|FileOptions.DeleteOnClose)) {
                    for(int i=0;i<8;i++) f.Write(data,0,data.Length);
                    f.Flush(true);
                }
                using(UdpClient receiver=new UdpClient(new IPEndPoint(IPAddress.Loopback,0)))
                using(UdpClient sender=new UdpClient()) {
                    receiver.Client.ReceiveTimeout=1000;
                    IPEndPoint ep=(IPEndPoint)receiver.Client.LocalEndPoint;
                    for(int i=0;i<50;i++) {
                        sender.Send(data,1024,ep);
                        IPEndPoint from=null;
                        receiver.Receive(ref from);
                    }
                }
                GraphicsProbe.Run();
                Thread.Sleep(5000);
                Usage self=new Usage(null);
                foreach(Frame f in r.Recent()) foreach(Usage u in f.Rows) if(u.Who.Pid==pid) self.Add(u);
                File.WriteAllText(report,"Self R W RX TX = "+String.Join(",",self.Bytes)+Environment.NewLine);
                if(self.Bytes[1]<8388608 || self.Bytes[2]<51200 || self.Bytes[3]<51200) throw new Exception("Traffic mismatch");
                File.AppendAllText(report,"samples="+self.Frames+" CPU="+self.CpuTicks+" ops="+self.Ops+" maxUs="+self.IoMax+" frameMaxUs="+self.FrameMax+Environment.NewLine);
                if(self.CpuTicks<=0 || self.Ops<=0 || self.IoMax<=0 || self.Frames<45 || self.FrameMax<65000 || r.Presents().Length<45)
                    throw new Exception("CPU / latency / frame check failed. "+r.Extra);
                for(int i=0;i<65 && r.LastSave==0 && r.Failure==null;i++) Thread.Sleep(1000);
                using(Store s=new Store(file,false)) {
                    Batch b=s.History(0,Batch.Now);
                    if(b.Count!=1 || b.Rows.Count<1) throw new Exception("First commit: "+r.Warning+" "+r.Failure);
                    Usage saved=b.Rows.Find(u=>u.Who.Pid==pid);
                    if(saved==null || saved.Frames!=self.Frames || saved.FrameMax!=self.FrameMax || saved.FrameWhen<=0 || saved.IoWhen<=0) throw new Exception("History peak mismatch");
                    Batch files=s.History(0,Batch.Now,1),peers=s.History(0,Batch.Now,2);
                    if(!files.Rows.Exists(u=>u.Who.Pid==pid && u.Target==file+".tmp" && u.Bytes[1]>=8388608))
                        throw new Exception("File correlation failed");
                    if(!peers.Rows.Exists(u=>u.Who.Pid==pid && u.Target.Contains("127.0.0.1:") && u.Bytes[2]==51200))
                        throw new Exception("Peer test failed");
                    Usage total=new Usage(null);
                    foreach(var u in files.Rows) total.Add(u);
                    foreach(var u in peers.Rows) total.Add(u);
                    if(String.Join(",",total.Bytes)!=String.Join(",",b.Total.Bytes)) throw new Exception("Detail totals mismatch");
                    File.AppendAllText(report,"File, peer, CPU, peak timestamps, DXGI, detail totals verified."+Environment.NewLine);
                    File.AppendAllText(report,"Active instances = "+b.Rows.Count+Environment.NewLine);
                }
                Thread.Sleep(2500);
            } finally { r.Dispose(); }
            if(r.Failure!=null || r.Warning!=null) throw new Exception(r.Failure+" "+r.Warning);
            using(Store s=new Store(file,false)) {
                Batch b=s.History(0,Batch.Now);
                if(b.Count!=2) throw new Exception("Expected two periods");
                File.AppendAllText(report,"Periods = "+b.Count+" Lost = "+b.Lost+" Buffers = "+b.Buffers+" Bad = "+b.Bad+Environment.NewLine+"PASS");
            }
            return 0;
        } catch(Exception ex) { File.AppendAllText(report,ex.ToString()); return 2; }
        finally { foreach(string suffix in new[]{"","-shm","-wal"}) if(File.Exists(file+suffix)) File.Delete(file+suffix); }
    }
}
}
