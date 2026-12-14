using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FlowScope {
// Windows' built-in SQLite. Use UTF-16 for paths, parameters and results.
internal sealed class Store : IDisposable {
    const string Lib="winsqlite3.dll";
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int sqlite3_open16(string path,out IntPtr db);
    [DllImport(Lib)] static extern int sqlite3_close(IntPtr db);
    [DllImport(Lib)] static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport(Lib)] static extern IntPtr sqlite3_errmsg16(IntPtr db);
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int sqlite3_prepare16_v2(IntPtr db,string sql,int n,out IntPtr stmt,IntPtr tail);
    [DllImport(Lib)] static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib)] static extern int sqlite3_reset(IntPtr stmt);
    [DllImport(Lib)] static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib)] static extern long sqlite3_last_insert_rowid(IntPtr db);
    [DllImport(Lib)] static extern int sqlite3_bind_int64(IntPtr stmt,int index,long value);
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int sqlite3_bind_text16(IntPtr stmt,int index,string value,int n,IntPtr destructor);
    [DllImport(Lib)] static extern long sqlite3_column_int64(IntPtr stmt,int index);
    [DllImport(Lib)] static extern IntPtr sqlite3_column_text16(IntPtr stmt,int index);
    IntPtr db;
    void Check(int rc) {
        if(rc!=0) throw new IOException("SQLite "+rc+" · "+(db==IntPtr.Zero ? "无法打开数据库" : Marshal.PtrToStringUni(sqlite3_errmsg16(db))));
    }
    sealed class Query : IDisposable {
        readonly Store owner;
        IntPtr stmt;
        public Query(Store owner,string sql) {
            this.owner=owner;
            owner.Check(sqlite3_prepare16_v2(owner.db,sql,-1,out stmt,IntPtr.Zero));
        }
        public void Bind(int col,long value) { owner.Check(sqlite3_bind_int64(stmt,col,value)); }
        // SQLITE_TRANSIENT 让 SQLite 立即复制字符串，避免绑定值在托管调用返回后失效。
        public void Bind(int col,string value) { owner.Check(sqlite3_bind_text16(stmt,col,value,-1,new IntPtr(-1))); }
        public long Num(int col) { return sqlite3_column_int64(stmt,col); }
        public string Str(int col) { return Marshal.PtrToStringUni(sqlite3_column_text16(stmt,col)); }
        public bool Read() {
            int rc=sqlite3_step(stmt);
            if(rc==100) return true;
            if(rc!=101) owner.Check(rc);
            return false;
        }
        public void Run() { while(Read()) {} owner.Check(sqlite3_reset(stmt)); }
        public void Dispose() { if(stmt!=IntPtr.Zero) sqlite3_finalize(stmt); stmt=IntPtr.Zero; }
    }
    void Exec(string sql) { using(Query q=new Query(this,sql)) q.Run(); }
    public Store(string file,bool initialize) {
        try {
            Check(sqlite3_open16(file,out db));
            Check(sqlite3_busy_timeout(db,5000));
            Exec("PRAGMA foreign_keys=ON");
            if(initialize) {
                Exec("PRAGMA journal_mode=WAL");
                Exec("PRAGMA synchronous=NORMAL");
                Exec("CREATE TABLE IF NOT EXISTS periods(id INTEGER PRIMARY KEY,begin_ms INTEGER,end_ms INTEGER,lost INTEGER,buffers INTEGER,bad INTEGER,capacity INTEGER,details INTEGER)");
                Exec("CREATE INDEX IF NOT EXISTS by_end ON periods(end_ms)");
                Exec("CREATE TABLE IF NOT EXISTS samples(period_id INTEGER NOT NULL REFERENCES periods(id) ON DELETE CASCADE,instance TEXT NOT NULL,pid INTEGER,name TEXT,rd INTEGER,wr INTEGER,rx INTEGER,tx INTEGER,kind INTEGER,target TEXT NOT NULL,cpu INTEGER,ops INTEGER,io INTEGER,imax INTEGER,itime INTEGER,frames INTEGER,frametime INTEGER,fmax INTEGER,ftime INTEGER,slow INTEGER,PRIMARY KEY(period_id,kind,instance,target)) WITHOUT ROWID");
            } else Exec("PRAGMA query_only=ON");
        } catch { Dispose(); throw; }
    }
    public void Dispose() { if(db!=IntPtr.Zero) sqlite3_close(db); db=IntPtr.Zero; }
    // 周期、进程汇总和明细同事务提交。若明细写入失败，回滚整批，避免重试产生孤立周期。
    public void Save(Batch b,long cutoff) {
        Exec("BEGIN IMMEDIATE");
        try {
            using(Query q=new Query(this,"INSERT INTO periods(begin_ms,end_ms,lost,buffers,bad,capacity,details) VALUES(?,?,?,?,?,?,?)")) {
                q.Bind(1,b.Start); q.Bind(2,b.End); q.Bind(3,b.Lost); q.Bind(4,b.Buffers); q.Bind(5,b.Bad); q.Bind(6,b.Capacity); q.Bind(7,b.WithDetails?1:0); q.Run();
            }
            long id=sqlite3_last_insert_rowid(db);
            using(Query q=new Query(this,"INSERT INTO samples VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)")) {
                foreach(List<Usage> list in new[]{b.Rows,b.Details}) {
                    if(list==null) continue;
                    foreach(Usage u in list) {
                        q.Bind(1,id); q.Bind(2,u.Who.Key); q.Bind(3,u.Who.Pid); q.Bind(4,u.Who.Name);
                        for(int i=0;i<4;i++) q.Bind(5+i,u.Bytes[i]);
                        q.Bind(9,u.Kind); q.Bind(10,u.Target); q.Bind(11,u.CpuTicks);
                        q.Bind(12,u.Ops); q.Bind(13,u.IoUs); q.Bind(14,u.IoMax); q.Bind(15,u.IoWhen);
                        q.Bind(16,u.Frames); q.Bind(17,u.FrameUs); q.Bind(18,u.FrameMax); q.Bind(19,u.FrameWhen); q.Bind(20,u.Slow);
                        q.Run();
                    }
                }
            }
            // cutoff 是 30 天汇总的截止点。将其向后推 23 天得到明细截止点，保留 kind=0 的行。
            if(cutoff>0) using(Query q=new Query(this,"DELETE FROM samples WHERE kind>0 AND period_id IN (SELECT id FROM periods WHERE details=1 AND end_ms<?)")) {
                q.Bind(1,cutoff+(Recorder.Retain-Recorder.DetailDays)*86400000L); q.Run();
                using(Query clear=new Query(this,"UPDATE periods SET details=0 WHERE details=1 AND end_ms<?")) {
                    clear.Bind(1,cutoff+(Recorder.Retain-Recorder.DetailDays)*86400000L); clear.Run();
                }
            }
            if(cutoff>0) using(Query q=new Query(this,"DELETE FROM periods WHERE end_ms < ?")) { q.Bind(1,cutoff); q.Run(); }
            Exec("COMMIT");
        } catch { try { Exec("ROLLBACK"); } catch {} throw; }
    }

    const string Join=" FROM periods p JOIN samples s ON s.period_id=p.id WHERE p.end_ms>? AND p.end_ms<=? AND s.kind=? ";
    // Select the recorded period containing a local-time bookmark. Do not bridge capture gaps.
    public Batch At(long point,int kind=0) {
        long end;
        using(Query q=new Query(this,"SELECT end_ms FROM periods WHERE begin_ms<=? AND end_ms>? ORDER BY end_ms LIMIT 1")) {
            q.Bind(1,point); q.Bind(2,point);
            if(!q.Read()) return new Batch {Rows=new List<Usage>(),Start=point,End=point};
            end=q.Num(0);
        }
        Batch result=History(end-1,end,kind);
        return result;
    }
    // 同一读事务内读取健康计数、排名和顶部总量。顶部总量只取进程行，防止重复累计明细。
    public Batch History(long start,long end,int kind=0) {
        Batch data=new Batch {Start=start,End=end,Rows=new List<Usage>()};
        Exec("BEGIN");
        try {
            using(Query q=new Query(this,"SELECT sum(lost),sum(buffers),sum(bad),count(*),max(end_ms),sum(capacity),sum(details),min(begin_ms) FROM periods WHERE end_ms>? AND end_ms<=?")) {
                q.Bind(1,start); q.Bind(2,end);
                if(q.Read()) {
                    data.Lost=q.Num(0); data.Buffers=q.Num(1); data.Bad=q.Num(2);
                    data.Count=q.Num(3); data.Last=q.Num(4); data.Capacity=q.Num(5); data.DetailCount=q.Num(6); data.First=q.Num(7);
                }
            }
            // A padded pair preserves the timestamp of the actual maximum across periods.
            string sql="SELECT instance,pid,name,sum(rd),sum(wr),sum(rx),sum(tx),target,sum(cpu),sum(ops),sum(io),"+
                "max(printf('%019lld%019lld',imax,itime)),sum(frames),sum(frametime),max(printf('%019lld%019lld',fmax,ftime)),sum(slow)"+
                Join+"GROUP BY instance,pid,name,target";
            if(kind!=0) sql+=" ORDER BY sum(rd+wr+rx+tx) DESC LIMIT 20001";
            using(Query q=new Query(this,sql)) {
                q.Bind(1,start); q.Bind(2,end); q.Bind(3,kind);
                while(q.Read()) {
                    if(kind!=0 && data.Rows.Count>=20000) {data.Limited=true;break;}
                    Usage row=new Usage(new Identity((int)q.Num(1),q.Str(2),q.Str(0))) {Kind=kind,Target=q.Str(7)};
                    for(int i=0;i<4;i++) row.Bytes[i]=q.Num(3+i);
                    row.CpuTicks=q.Num(8); row.Ops=q.Num(9); row.IoUs=q.Num(10);
                    Peak(q.Str(11),out row.IoMax,out row.IoWhen);
                    row.Frames=q.Num(12); row.FrameUs=q.Num(13);
                    Peak(q.Str(14),out row.FrameMax,out row.FrameWhen);row.Slow=q.Num(15);
                    data.Rows.Add(row);
                }
            }
            using(Query q=new Query(this,"SELECT sum(rd),sum(wr),sum(rx),sum(tx),sum(cpu)"+Join)) {
                q.Bind(1,start);q.Bind(2,end);q.Bind(3,0);
                if(q.Read()) { for(int i=0;i<4;i++) data.Total.Bytes[i]=q.Num(i); data.Total.CpuTicks=q.Num(4); }
            }
            return data;
        } finally { Exec("ROLLBACK"); }
    }
    // 两个 19 位整数按固定宽度拼接，SQL 取最大字符串时先比峰值，相同则取较晚时间。
    static void Peak(string pair,out long value,out long stamp) {
        value=long.Parse(pair.Substring(0,19),CultureInfo.InvariantCulture);
        stamp=long.Parse(pair.Substring(19),CultureInfo.InvariantCulture);
    }
    // 名称和目标字符串来自系统，可能包含逗号、换行或公式前缀。导出前统一转义。
    static string CsvName(string name) {
        string safe=name.Replace("\r"," ").Replace("\n"," ").Replace("\t"," ").Replace("\"","\"\"");
        string t=safe.TrimStart();
        if(t.Length>0 && "=+-@".IndexOf(t[0])>=0) safe="'"+safe;
        return "\""+safe+"\"";
    }
    static string Decimal(double x) {return x.ToString("0.######",CultureInfo.InvariantCulture);}
    static string EventStamp(long ticks) {
        return ticks<=0?"":DateTime.FromFileTimeUtc(ticks).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ",CultureInfo.InvariantCulture);
    }
    public static void ExportFrames(string file,FrameSample[] samples,string filter) {
        using(StreamWriter w=new StreamWriter(file,false,new UTF8Encoding(true))) {
            w.WriteLine("PresentUTC,Instance,PID,Process,Stream,FrameMs");
            foreach(FrameSample f in samples) if(Match(f.Who.Name,f.Who.Pid,filter))
                w.WriteLine("{0},{1},{2},{3},{4},{5}",EventStamp(f.When),f.Who.Key,f.Who.Pid,CsvName(f.Who.Name),f.Stream,Decimal(f.Us/1000.0));
        }
    }
    // 直接从查询结果逐行写入，不受界面前 20,000 条明细限制。周期健康字段会在多行中重复。
    public void Export(string file,long start,long end,string filter,int kind=0,bool graphics=false) {
        string sql="SELECT begin_ms,end_ms,instance,pid,name,rd,wr,rx,tx,target,cpu,ops,io,imax,itime,frames,frametime,fmax,ftime,slow,capacity,lost,buffers,bad"+Join+"ORDER BY p.end_ms";
        using(Query q=new Query(this,sql))
        using(StreamWriter w=new StreamWriter(file,false,new UTF8Encoding(true))) {
            q.Bind(1,start); q.Bind(2,end);q.Bind(3,kind);
            w.Write("StartUTC,EndUTC,Instance,PID,Process,DiskReadBytes,DiskWriteBytes,ReceiveBytes,SendBytes");
            if(kind==0) w.Write(",CpuSeconds,CpuPercent,DiskTimedOps,DiskAvgMs,DiskMaxMs,DiskMaxUTC,FrameIntervals,PresentFPS,FrameAvgMs,FrameMaxMs,FrameMaxUTC,FramesOver33ms");
            else if(kind==1) w.Write(",FilePath,DiskTimedOps,DiskAvgMs,DiskMaxMs,DiskMaxUTC");
            else w.Write(",Peer");
            w.WriteLine(",PeriodLostEvents,PeriodLostBuffers,PeriodParseErrors");
            while(q.Read()) {
                string name=q.Str(4),target=q.Str(9);
                if(!Match(name,(int)q.Num(3),filter) && (kind==0 || target.IndexOf(filter,StringComparison.OrdinalIgnoreCase)<0)) continue;
                if(graphics && q.Num(15)==0) continue;
                w.Write("{0},{1},{2},{3},{4},{5},{6},{7},{8}",Stamp(q.Num(0)),Stamp(q.Num(1)),q.Str(2),q.Num(3),CsvName(name),q.Num(5),q.Num(6),q.Num(7),q.Num(8));
                if(kind==0) w.Write(",{0},{1}",Decimal(q.Num(10)/1e7),q.Num(20)>0?Decimal(100.0*q.Num(10)/q.Num(20)):"");
                else w.Write(","+CsvName(target));
                if(kind!=2) {
                    long ops=q.Num(11);
                    w.Write(",{0},{1},{2},{3}",ops,ops==0?"":Decimal(q.Num(12)/1000.0/ops),ops==0?"":Decimal(q.Num(13)/1000.0),EventStamp(q.Num(14)));
                }
                if(kind==0) {
                    long count=q.Num(15);
                    w.Write(",{0},{1},{2},{3},{4},{5}",count,count==0?"":Decimal(count*1e6/q.Num(16)),
                        count==0?"":Decimal(q.Num(16)/1000.0/count),count==0?"":Decimal(q.Num(17)/1000.0),EventStamp(q.Num(18)),q.Num(19));
                }
                w.WriteLine(",{0},{1},{2}",q.Num(21),q.Num(22),q.Num(23));
            }
        }
    }
    static string Stamp(long ms) { return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ",CultureInfo.InvariantCulture); }
    public static bool Match(string name,int pid,string filter) {
        return String.IsNullOrEmpty(filter) || name.IndexOf(filter,StringComparison.OrdinalIgnoreCase)>=0 || pid.ToString()==filter;
    }
}
internal sealed class Batch {
    public long Start,End,Lost,Buffers,Bad,Count,Last,First,Capacity,DetailCount;
    public bool Limited,WithDetails;
    public Usage Total=new Usage(null);
    public List<Usage> Details;
    public List<Usage> Rows;
    public static long Now { get {return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();} }
}
}
