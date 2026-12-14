using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace FlowScope {
internal sealed class Frame {
    public List<Usage> Rows,Details;
    public double Seconds;
    public DateTime Time;
    public Usage Total;
}
// 协调 ETW 消费线程、后台采样线程和 UI 线程。启动和释放互斥量必须在同一线程执行。
internal sealed class Recorder : IDisposable {
    public const int Period=60;
    public const int Retain=30,DetailDays=7;
    public const int Tick=2;
    public const int Points=60;
    readonly string file;
    readonly Meter meter=new Meter();
    readonly Kernel kernel;
    readonly CpuSampler cpu=new CpuSampler();
    public string Extra {get {return kernel.GraphicsWarning+(cpuFailed?" CPU 采样不可用":"");}}
    public FrameSample[] Presents() {return meter.Presents.Recent();}
    volatile bool cpuFailed;
    readonly Queue<Frame> frames=new Queue<Frame>();
    readonly ManualResetEvent quit=new ManualResetEvent(false);
    readonly Mutex mutex=new Mutex(false,@"Global\FlowScope.ProcessIO.v2");
    readonly Queue<Batch> pending=new Queue<Batch>();
    Thread worker;
    Store store;
    bool owns;
    long start,lastLost,lastBuffers,lastBad,nextPrune;
    public volatile string Warning,Failure;
    public long Lost,Buffers,Bad,LastSave;
    public volatile int Queued;
    public Recorder(string file,bool privacy=false) { meter.Private=privacy; this.file=file; kernel=new Kernel(meter); }
    public void Start() {
        try {
            try { owns=mutex.WaitOne(0); } catch(AbandonedMutexException) {owns=true;}
            if(!owns) throw new InvalidOperationException("采集器已运行，请从任务栏托盘打开。");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            store=new Store(file,true);
            start=Batch.Now;
            kernel.Start();
            cpuFailed=!cpu.Read(meter);
            worker=new Thread(Loop) {IsBackground=true,Name="SQLite"};
            worker.Start();
        } catch { Dispose(); throw; }
    }
    public Frame[] Recent() { lock(frames) return frames.ToArray(); }
    void Stats() {
        kernel.Stats();
        Lost=kernel.Lost; Buffers=kernel.BuffersLost; Bad=Interlocked.Read(ref meter.Bad);
    }
    // 记录本周期内新增的丢失量。CPU 容量用 100 ns 表示，与进程时间差的单位保持一致。
    void Capture() {
        long end=Batch.Now;
        List<Usage> details;
        List<Usage> rows=meter.Take(false,out details);
        if(end<=start && rows.Count==0) return;
        pending.Enqueue(new Batch {Start=Math.Min(start,end),End=end,Rows=rows,Details=details,WithDetails=!meter.Private,
            Capacity=Math.Max(1L,end-start)*10000L*Environment.ProcessorCount,
            Lost=Math.Max(0,Lost-lastLost),Buffers=Math.Max(0,Buffers-lastBuffers),Bad=Math.Max(0,Bad-lastBad)});
        lastLost=Lost; lastBuffers=Buffers; lastBad=Bad;
        start=end;
        Queued=pending.Count;
    }
    // 仅在事务成功后移除队首。写入失败时保留原始起止时间，下一次重试重新打开连接。
    void Commit() {
        try {
            if(store==null) store=new Store(file,true);
            while(pending.Count>0) {
                Batch b=pending.Peek();
                bool prune=b.End>=nextPrune;
                store.Save(b,prune ? b.End-Retain*86400000L : 0);
                if(prune) nextPrune=b.End+3600000;
                LastSave=b.End;
                pending.Dequeue();
                Queued=pending.Count;
            }
            Warning=null;
        } catch(Exception ex) {
            Warning="写入失败，正在重试 · "+ex.Message;
            if(store!=null) store.Dispose();
            store=null;
        }
    }
    void Loop() {
        // 实时速率使用两次采样的实际时间差。数据库时间轴另用 UTC，便于跨程序比对。
        Stopwatch clock=Stopwatch.StartNew();
        long prev=0,lastBatch=0;
        try {
            while(!quit.WaitOne(Tick*1000)) {
                if(kernel.Failure!=null) { Failure=kernel.Failure; break; }
                long now=clock.ElapsedMilliseconds;
                cpuFailed=!cpu.Read(meter);
                List<Usage> details;
                Frame frame=new Frame {Seconds=Math.Max(0.001,(now-prev)/1000.0),Time=DateTime.Now,
                    Rows=meter.Take(true,out details),Details=details,Total=new Usage(null)};
                prev=now;
                foreach(Usage u in frame.Rows) frame.Total.Add(u);
                lock(frames) {
                    frames.Enqueue(frame);
                    if(frames.Count>Points) frames.Dequeue();
                }
                Stats();
                if(now-lastBatch>=Period*1000) {
                    Capture(); lastBatch=now; Commit();
                } else if(pending.Count>0 && (now-lastBatch)%10000<2500) Commit();
                // 限制连续写入失败时的内存增长。走 finally 仍会尝试保存最后一批。
                if(pending.Count>=60) { Failure="连续 60 个周期无法写入，已停止采集。"; break; }
            }
        } catch(Exception ex) { Failure=ex.Message; }
        finally {
            try {
                cpu.Read(meter);
                // 停止会话并处理剩余缓冲区后再封存最后一个周期，包含未满一分钟的数据。
                kernel.Dispose();
                if(kernel.Failure!=null) Failure=kernel.Failure;
                Stats(); Capture(); Commit();
            } catch(Exception ex) { Failure=ex.Message; }
            if(store!=null) store.Dispose();
            store=null;
        }
    }
    public void Dispose() {
        quit.Set();
        if(worker!=null && worker.IsAlive) worker.Join();
        else if(worker==null) kernel.Dispose();
        if(store!=null) store.Dispose();
        if(owns) mutex.ReleaseMutex();
        mutex.Dispose(); quit.Dispose();
    }
}
}
