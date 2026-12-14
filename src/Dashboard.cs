using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FlowScope {
internal static class Program {
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    public static bool Private;
    public static bool Admin {
        get { using(WindowsIdentity id=WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
    }
    // 仅转发明确支持的启动选项，避免提升权限时丢失用户选择的仅汇总模式。
    public static bool Elevate(bool tray) {
        try {
            Process.Start(new ProcessStartInfo(Application.ExecutablePath,"--elevated"+(tray?" --tray":"")+(Private?" --private":""))
                { UseShellExecute=true,Verb="runas",WorkingDirectory=AppDomain.CurrentDomain.BaseDirectory }).Dispose();
            return true;
        } catch(System.ComponentModel.Win32Exception ex) {
            if(ex.NativeErrorCode!=1223) MessageBox.Show(ex.Message,"FlowScope");
            return false;
        }
    }
    [STAThread] static void Main(string[] args) {
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Private=args.Contains("--private");
        bool readOnly=args.Contains("--history"), tray=args.Contains("--tray");
        if(!readOnly && !Admin && !args.Contains("--elevated") && Elevate(tray)) return;
        string folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"FlowScope");
        using(Dashboard form=new Dashboard(folder,!readOnly && Admin,tray)) Application.Run(form);
    }
}

internal sealed class Dashboard : Form {
    readonly string file;
    readonly ComboBox range=new ComboBox();
    readonly CheckBox combine=new CheckBox();
    readonly TextBox filter=new TextBox();
    readonly Button[] tabs={new Button{Text="进程总览"},new Button{Text="磁盘延迟"},new Button{Text="文件路径"},new Button{Text="网络对端"},new Button{Text="游戏帧时间"}};
    readonly Button framesButton=new Button {Text="逐帧快照"};
    readonly Label cpuLabel=new Label();
    int page;
    // 进程、磁盘延迟和帧时间共享汇总行。文件与网络页使用独立的明细类型。
    int Kind {get {return page==2?1:page==3?2:0;}}
    double capacity;
    readonly Grid grid=new Grid();
    readonly Cards cards=new Cards();
    readonly Button record=new Button(),export=new Button(),refresh=new Button(),hide=new Button();
    readonly Label title=new Label(),status=new Label(),subtitle=new Label(),hint=new Label(),footer=new Label(),searchLabel=new Label();
    readonly NotifyIcon tray=new NotifyIcon();
    readonly Timer timer=new Timer {Interval=750};
    readonly ToolTip tip=new ToolTip();
    readonly int[] minutes={0,5,60,1440,10080,43200,-1};
    long bookmark;
    int previousRange;
    bool adjusting;
    bool Anchored {get {return range.SelectedIndex==minutes.Length-1;}}
    readonly bool autoStart,startHidden;
    Recorder recorder;
    List<Usage> data=new List<Usage>(),view=new List<Usage>();
    Batch history;
    Frame current;
    bool working,exporting;
    int order=6;
    bool desc=true;
    double span=1;
    float scale;
    string error,notified;
    bool Live { get {return range.SelectedIndex==0;} }
    int Px(int n) {return (int)Math.Round(n*scale);}
    public Dashboard(string folder,bool autoStart,bool startHidden) {
        file=Path.Combine(folder,"activity-v2.sqlite");
        this.autoStart=autoStart; this.startHidden=startHidden;
        Text="FlowScope 2  ·  进程资源监控";
        AutoScaleMode=AutoScaleMode.None;
        using(Graphics g=CreateGraphics()) scale=g.DpiX/96f;
        Font=Design.Font(9.5f,false); ForeColor=Design.Ink; BackColor=Design.Paper;
        StartPosition=FormStartPosition.CenterScreen;
        MinimumSize=new Size(Px(885),Px(580));
        Rectangle screen=Screen.FromControl(this).WorkingArea;
        ClientSize=new Size(Math.Min(Px(1190),screen.Width-Px(42)),Math.Min(Px(785),screen.Height-Px(72)));
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        tray.Icon=Icon; tray.Text="FlowScope · 进程资源监控";
        ContextMenuStrip menu=new ContextMenuStrip();
        menu.Items.Add("显示监控面板",null,delegate {Restore();});
        menu.Items.Add("退出并保存",null,delegate {Close();});
        tray.ContextMenuStrip=menu;
        tray.DoubleClick+=delegate {Restore();};
        title.Text="FlowScope"; title.Font=Design.Font(19,true);
        title.ForeColor=Design.Ink;
        subtitle.Text="2   /   进程监控"; subtitle.ForeColor=Design.Muted;
        status.Font=Design.Font(9.5f,true);
        hint.ForeColor=footer.ForeColor=searchLabel.ForeColor=Design.Muted;
        hint.Font=footer.Font=Design.Font(9,false);
        searchLabel.Text="筛选";
        foreach(Label l in new[]{title,subtitle,status,hint,footer,searchLabel}) {
            l.TextAlign=ContentAlignment.MiddleLeft; l.AutoEllipsis=true;
        }
        foreach(Button b in new[]{record,hide,refresh,export,framesButton}.Concat(tabs)) {
            b.FlatStyle=FlatStyle.Flat; b.FlatAppearance.BorderColor=Design.Line;
            b.BackColor=Color.White; b.ForeColor=Design.Ink;
            b.Cursor=Cursors.Hand; b.UseVisualStyleBackColor=false;
        }
        hide.Text="移到托盘"; record.Text="开始采集"; export.Text="导出 CSV"; refresh.Text="刷新";
        hide.Click+=delegate { Hide(); };
        record.Click+=delegate { if(recorder==null) Start(); else Stop(); };
        refresh.Click+=delegate { if(!Anchored || ChooseTime()) LoadHistory(); };
        export.Click+=delegate {Export();};
        tip.SetToolTip(export,"导出所选历史范围内符合筛选条件的逐周期明细，保留各进程实例");
        tip.SetToolTip(hide,"双击托盘图标可恢复窗口。关闭窗口将停止采集并保存。");
        tip.SetToolTip(cards,"全机总量，不受下方筛选影响。实时曲线展示最近约两分钟，各自独立缩放。");
        tip.SetToolTip(filter,"输入进程名的一部分，或完整 PID");
        tip.SetToolTip(footer,file);
        range.DropDownStyle=ComboBoxStyle.DropDownList;
        range.Items.AddRange(new object[]{"实时速率","近 5 分钟","近 1 小时","近 24 小时","近 7 天","近 30 天","定位时间…"});
        range.SelectedIndex=autoStart?0:3; previousRange=range.SelectedIndex;
        combine.Text="合并同名进程";
        range.SelectedIndexChanged+=delegate {
            if(adjusting) return;
            if(Anchored && !ChooseTime()) {
                adjusting=true;range.SelectedIndex=previousRange;adjusting=false;
                return;
            }
            previousRange=range.SelectedIndex;SwitchRange();
        };
        filter.TextChanged+=delegate {RenderRows();};
        combine.CheckedChanged+=delegate {RenderRows();};
        cpuLabel.ForeColor=Design.Muted; cpuLabel.TextAlign=ContentAlignment.MiddleRight;
        cpuLabel.Font=Design.Font(9.5f,true); cpuLabel.AutoEllipsis=true;
        Controls.Add(cpuLabel);
        tip.SetToolTip(cpuLabel,"可采样进程的 CPU 时间总和 ÷ 所有逻辑处理器在采集期间的可用时间");
        tip.SetToolTip(filter,"进程名、完整 PID，或文件路径、对端 IP 和端口片段");
        for(int i=0;i<tabs.Length;i++) {
            int target=i;
            tabs[i].Click+=delegate {ChangePage(target);};
            Controls.Add(tabs[i]);
        }
        Controls.Add(framesButton);
        framesButton.Click+=delegate {OpenFrames();};
        tip.SetToolTip(framesButton,"查看最近两分钟内的应用提交间隔，按交换链选择并导出逐帧 CSV");
        tip.SetToolTip(export,"导出所选历史范围和筛选条件下的逐分钟记录。文件路径和对端仅在对应页导出。");
        SetupGrid();
        Controls.AddRange(new Control[]{title,subtitle,status,record,hide,cards,range,combine,searchLabel,filter,refresh,export,hint,grid,footer});
        Resize+=delegate {
            if(WindowState==FormWindowState.Minimized) Hide();
            else Arrange();
        };
        timer.Tick+=delegate { UpdateDisplay(); };
        ConfigureColumns(); Arrange(); Buttons();
    }
    void Arrange() {
        int pad=Px(22), right=ClientSize.Width-pad;
        title.SetBounds(pad-3,Px(9),Px(153),Px(43));
        subtitle.SetBounds(pad+Px(153),Px(15),Px(116),Px(36));
        status.SetBounds(pad+Px(275),Px(15),right-pad-Px(517),Px(36));
        record.SetBounds(right-Px(215),Px(15),Px(103),Px(34));
        hide.SetBounds(right-Px(101),Px(15),Px(101),Px(34));
        cards.SetBounds(pad,Px(65),right-pad,Px(114));
        range.SetBounds(pad,Px(200),Px(133),Px(30));
        searchLabel.SetBounds(pad+Px(152),Px(197),Px(38),Px(30));
        filter.SetBounds(pad+Px(191),Px(200),Px(178),Px(30));
        combine.SetBounds(pad+Px(390),Px(197),Px(143),Px(30));
        refresh.SetBounds(right-Px(198),Px(195),Px(80),Px(34));
        export.SetBounds(right-Px(108),Px(195),Px(108),Px(34));
        for(int i=0;i<tabs.Length;i++) tabs[i].SetBounds(pad+Px(i*107),Px(242),Px(103),Px(33));
        framesButton.SetBounds(right-Px(108),Px(242),Px(108),Px(33));
        int available=right-pad-Px(660);
        cpuLabel.SetBounds(pad+Px(540),Px(242),Math.Max(0,available),Px(33));
        hint.SetBounds(pad-2,Px(278),right-pad,Px(30));
        grid.SetBounds(pad,Px(311),right-pad,Math.Max(Px(100),ClientSize.Height-Px(356)));
        footer.SetBounds(pad-2,ClientSize.Height-Px(40),right-pad,Px(33));
    }
    void SetupGrid() {
        grid.BackgroundColor=Color.White; grid.BorderStyle=BorderStyle.None; grid.RowHeadersVisible=false;
        grid.AllowUserToAddRows=grid.AllowUserToDeleteRows=grid.AllowUserToResizeRows=false;
        grid.AllowUserToResizeColumns=false; grid.MultiSelect=false; grid.ReadOnly=true;
        grid.VirtualMode=true; grid.SelectionMode=DataGridViewSelectionMode.FullRowSelect;
        grid.CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal; grid.GridColor=Design.Paper;
        grid.EnableHeadersVisualStyles=false;
        grid.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersHeight=Px(40); grid.RowTemplate.Height=Px(35);
        grid.ColumnHeadersBorderStyle=DataGridViewHeaderBorderStyle.None;
        grid.ColumnHeadersDefaultCellStyle.BackColor=Color.FromArgb(229,236,245);
        grid.ColumnHeadersDefaultCellStyle.ForeColor=Design.Ink;
        grid.ColumnHeadersDefaultCellStyle.SelectionBackColor=grid.ColumnHeadersDefaultCellStyle.BackColor;
        grid.ColumnHeadersDefaultCellStyle.Font=Design.Font(9.5f,true);
        grid.DefaultCellStyle.SelectionBackColor=Color.FromArgb(221,235,255);
        grid.DefaultCellStyle.SelectionForeColor=Design.Ink;
        grid.DefaultCellStyle.Padding=new Padding(Px(8),0,Px(8),0);
        grid.AlternatingRowsDefaultCellStyle.BackColor=Color.FromArgb(249,251,253);
        grid.CellValueNeeded+=delegate(object sender,DataGridViewCellValueEventArgs e) {
            if(e.RowIndex<0 || e.RowIndex>=view.Count || e.ColumnIndex<0 || e.ColumnIndex>=keys.Length) return;
            e.Value=Format(view[e.RowIndex],keys[e.ColumnIndex]);
        };
        grid.ColumnHeaderMouseClick+=delegate(object sender,DataGridViewCellMouseEventArgs e) {
            desc=e.ColumnIndex==order ? !desc : keys[e.ColumnIndex]!=0 && keys[e.ColumnIndex]!=10;
            order=e.ColumnIndex; RenderRows();
        };
        grid.CellDoubleClick+=delegate(object sender,DataGridViewCellEventArgs e) {
            if(e.RowIndex<0 || e.RowIndex>=view.Count) return;
            Usage u=view[e.RowIndex];
            int key=e.ColumnIndex>=0 && e.ColumnIndex<keys.Length?keys[e.ColumnIndex]:-1;
            if(!Live && !working && (key==12 || key==17)) {
                long stamp=key==12?u.IoWhen:u.FrameWhen;
                if(stamp>0) {
                    bookmark=new DateTimeOffset(DateTime.FromFileTimeUtc(stamp)).ToUnixTimeMilliseconds();
                    adjusting=true;range.SelectedIndex=previousRange=minutes.Length-1;adjusting=false;
                    SwitchRange();
                }
                return;
            }
            if(Kind>0) {
                using(Form box=new Form {Text=u.Who.Name+" · "+(Kind==1?"文件路径":"网络对端"),StartPosition=FormStartPosition.CenterParent,
                    Width=Px(680),Height=Px(190),Font=Font,MinimizeBox=false}) {
                    TextBox txt=new TextBox {Text=u.Target,Multiline=true,ReadOnly=true,Dock=DockStyle.Fill,BackColor=Color.White,ScrollBars=ScrollBars.Vertical};
                    box.Controls.Add(txt); box.ShowDialog(this);
                }
            } else if(page==4 && Live && recorder!=null) OpenFrames(u.Who.Pid.ToString());
            else filter.Text=u.Who.Pid<0?u.Who.Name:u.Who.Pid.ToString();
        };
    }
    readonly string[] heads={"进程","PID","磁盘读取","磁盘写入","网络接收","网络发送","总计","CPU","平均延迟","最高延迟","文件路径","计时 I/O","峰值时间","提交 FPS","平均帧时","最长帧时",">33 ms","峰值时间","帧间隔数","CPU 秒"};
    readonly int[] widths={150,72,109,109,109,109,105,82,103,103,340,86,184,100,106,109,88,184,102,100};
    readonly int[][] layouts={new[]{0,1,7,2,3,4,5,8,13,6},new[]{0,1,2,3,11,8,9,12},new[]{0,1,10,2,3,8,9},new[]{0,1,10,4,5,6},new[]{0,1,7,13,14,15,16,17,18}};
    int[] keys=new int[0];
    // 把页面列序号映射到统一指标编号，单元格格式化与排序都使用同一编号。
    void ConfigureColumns() {
        grid.SuspendLayout();
        grid.RowCount=0; grid.Columns.Clear(); keys=layouts[page];
        order=page==0?9:page==1?6:page==2?3:page==3?5:3;
        desc=true;
        for(int i=0;i<keys.Length;i++) {
            int k=keys[i];
            string text=k==10 && page==3?"协议  ·  远程 IP 与端口":heads[k];
            DataGridViewTextBoxColumn col=new DataGridViewTextBoxColumn {HeaderText=text,
                AutoSizeMode=DataGridViewAutoSizeColumnMode.Fill,FillWeight=widths[k],MinimumWidth=Px(k==10?265:k==0?124:widths[k]-4),SortMode=DataGridViewColumnSortMode.Programmatic};
            if(k!=0 && k!=10) col.DefaultCellStyle.Alignment=col.HeaderCell.Style.Alignment=DataGridViewContentAlignment.MiddleRight;
            else col.HeaderCell.Style.Padding=new Padding(Px(8),0,0,0);
            if(k>=2 && k<=5) col.DefaultCellStyle.ForeColor=Design.Colors[k-2];
            if(k==1 || k==12 || k==17) col.DefaultCellStyle.ForeColor=Design.Muted;
            if(k==7 || k==13) col.DefaultCellStyle.ForeColor=Design.Brand;
            if(k==9 || k==15) col.DefaultCellStyle.ForeColor=Design.Warning;
            if(k==13) col.ToolTipText="活跃期的平均 Present 调用频率。每个周期按最活跃的交换链计算。";
            if(k==7) col.ToolTipText="CPU 时间占整个采集时段全部逻辑处理器时间的比例";
            if(k==12 || k==17) col.ToolTipText="在历史模式双击时间，定位到该时间所在的采集周期";
            if(k==16) col.ToolTipText="超过 33.333 毫秒的帧间隔数";
            if(k==6) col.ToolTipText="本行各方向的字节数之和";
            grid.Columns.Add(col);
        }
        grid.ResumeLayout();
    }
    bool ChooseTime() {
        using(Form dialog=new Form {Text="定位采集时间",StartPosition=FormStartPosition.CenterParent,FormBorderStyle=FormBorderStyle.FixedDialog,
            MaximizeBox=false,MinimizeBox=false,Font=Font,ClientSize=new Size(Px(420),Px(155))}) {
            Label note=new Label{Text="输入本地时间，查看该时刻所在的已保存周期。",ForeColor=Design.Muted};
            DateTimePicker picker=new DateTimePicker{Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd   HH:mm:ss",ShowUpDown=true,
                Value=bookmark>0?DateTimeOffset.FromUnixTimeMilliseconds(bookmark).LocalDateTime:DateTime.Now.AddSeconds(-70)};
            Button ok=new Button{Text="查看",DialogResult=DialogResult.OK};
            Button cancel=new Button{Text="取消",DialogResult=DialogResult.Cancel};
            note.SetBounds(Px(18),Px(16),Px(384),Px(26));picker.SetBounds(Px(18),Px(50),Px(384),Px(32));
            ok.SetBounds(Px(193),Px(100),Px(100),Px(34));cancel.SetBounds(Px(302),Px(100),Px(100),Px(34));
            dialog.Controls.AddRange(new Control[]{note,picker,ok,cancel});dialog.AcceptButton=ok;dialog.CancelButton=cancel;
            if(dialog.ShowDialog(this)!=DialogResult.OK) return false;
            bookmark=new DateTimeOffset(picker.Value).ToUnixTimeMilliseconds();
            return true;
        }
    }
    // 同类历史视图共享一次查询。跨类型切换时保留时间范围，重新加载对应明细。
    void ChangePage(int target) {
        if(working || target==page) return;
        int previous=Kind;
        page=target;
        view=new List<Usage>();
        ConfigureColumns();
        if(Live || previous!=Kind) SwitchRange();
        else {Buttons();RenderRows();}
    }
    void OpenFrames(string query=null) {
        if(recorder==null) return;
        FrameSample[] snapshot=recorder.Presents();
        using(FrameInspector viewer=new FrameInspector(snapshot,query??filter.Text.Trim())) viewer.ShowDialog(this);
    }
    double Metric(Usage u,int k) {
        if(k>=2 && k<=5) return u.Bytes[k-2];
        switch(k) {
            case 1:return u.Who.Pid;
            case 6:return u.Total;
            case 7:return capacity<=0?0:100.0*u.CpuTicks/capacity;
            case 8:return u.Latency;
            case 9:return u.IoMax/1000.0;
            case 11:return u.Ops;
            case 12:return u.IoWhen;
            case 13:return u.Fps;
            case 14:return u.FrameMs;
            case 15:return u.FrameMax/1000.0;
            case 16:return u.Slow;
            case 17:return u.FrameWhen;
            case 18:return u.Frames;
            default:return u.CpuTicks/1e7;
        }
    }
    string Format(Usage u,int k) {
        if(k==0) return u.Who.Name;
        if(k==1) return u.Who.Pid<0?"—":u.Who.Pid.ToString();
        if(k==10) return u.Target;
        double v=Metric(u,k);
        if(k>=2 && k<=6) return Design.Size(v/span,Live);
        if(k==7) return capacity<=0?"—":v>0 && v<.01?"<0.01%":v.ToString("0.##")+"%";
        if(k==12 || k==17) return v<=0?"—":DateTime.FromFileTimeUtc(k==12?u.IoWhen:u.FrameWhen).ToLocalTime().ToString("MM-dd HH:mm:ss.fff");
        if(k==8 || k==9) return u.Ops==0?"—":v.ToString("0.000")+" ms";
        if(k>=13 && k<=18 && u.Frames==0) return "—";
        if(k==14 || k==15) return v.ToString("0.00")+" ms";
        if(k==13) return v.ToString("0.0");
        return v.ToString("N0");
    }
    protected override void OnShown(EventArgs e) {
        base.OnShown(e);
        tray.Visible=true;
        if(autoStart) Start(); else SwitchRange();
        timer.Start();
        if(startHidden && recorder!=null) Hide();
    }
    void Restore() {
        Show(); WindowState=FormWindowState.Normal; Activate(); UpdateDisplay();
    }
    void Start() {
        if(!Program.Admin) { if(Program.Elevate(false)) Close(); return; }
        try {
            Recorder r=new Recorder(file,Program.Private);
            r.Start(); recorder=r; error=null; current=null;
            range.SelectedIndex=0;
            SwitchRange();
        } catch(Exception ex) {
            error=ex.Message;
            MessageBox.Show(this,error,"FlowScope · 无法采集",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            range.SelectedIndex=2;
        }
        Buttons();
    }
    void Stop() {
        if(recorder==null) return;
        Recorder r=recorder; recorder=null;
        r.Dispose();
        error=r.Failure;
        if(r.Queued>0) error="有 "+r.Queued+" 个周期未保存 · "+r.Warning;
        if(!String.IsNullOrEmpty(error)) MessageBox.Show(this,error,"FlowScope",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        Buttons();
        if(!closing) {
            if(Live) range.SelectedIndex=2;
            else if(!working) LoadHistory();
        }
    }
    void Buttons() {
        record.Text=recorder==null?"开始采集":"停止采集";
        record.BackColor=recorder==null?Design.Brand:Color.White;
        record.ForeColor=recorder==null?Color.White:Design.Ink;
        range.Enabled=!working;
        record.Enabled=!working || recorder!=null;
        for(int i=0;i<tabs.Length;i++) {
            tabs[i].Enabled=!working;
            tabs[i].ForeColor=page==i?Color.White:Design.Ink;
            tabs[i].BackColor=page==i?Design.Brand:Color.White;
        }
        framesButton.Enabled=Live && recorder!=null;
        combine.Enabled=Kind==0 && page!=4;
        refresh.Enabled=!Live && !working; refresh.Text=Anchored?"改时间":"刷新";
        export.Enabled=!Live && !working && !exporting && history!=null && history.Rows.Count>0;
        export.Text=exporting?"导出中…":"导出 CSV";
        UpdateStatus();
    }
    void UpdateStatus() {
        bool on=recorder!=null;
        string alert=on ? (recorder.Failure??recorder.Warning) : error;
        status.Text=alert!=null?"●  采集异常":on?"●  正在采集    ·    ETW":"○  未采集    ·    历史查看";
        status.ForeColor=alert!=null?Design.Warning:on?Design.Green:Design.Muted;
        footer.ForeColor=alert!=null?Design.Warning:Design.Muted;
        if(alert!=null) footer.Text=alert;
        else if(on && !String.IsNullOrEmpty(recorder.Extra)) {footer.Text=recorder.Extra; footer.ForeColor=Design.Warning;}
        else if(on) {
            long saved=recorder.LastSave;
            bool issues=recorder.Lost+recorder.Buffers+recorder.Bad>0;
            if(issues) footer.ForeColor=Design.Warning;
            footer.Text=(Program.Private?"仅存汇总 · 30 天":"汇总 30 天 · 路径和 IP 7 天")+"     |     "+(saved==0?"等待首次保存":"上次保存 "+LocalTime(saved))+
                "     |     丢失事件 "+recorder.Lost+"    丢失缓冲区 "+recorder.Buffers+"    解析异常 "+recorder.Bad;
        } else footer.Text="数据位置    "+file;
    }
    static string LocalTime(long ms) {return DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("MM-dd HH:mm:ss");}
    void UpdateDisplay() {
        if(recorder!=null && recorder.Failure!=null) { RestoreForError(); Stop(); return; }
        string problem=recorder==null ? null : recorder.Warning;
        if(problem!=null && notified!=problem && !Visible)
            tray.ShowBalloonTip(8000,"FlowScope · 暂时无法保存",problem,ToolTipIcon.Warning);
        notified=problem;
        if(!Visible) return;
        UpdateStatus();
        if(!Live || recorder==null) return;
        Frame[] frames=recorder.Recent();
        if(frames.Length==0 || current==frames[frames.Length-1]) return;
        current=frames[frames.Length-1];
        cards.Frames=frames; cards.Total=current.Total; cards.Empty=false; cards.Span=span=current.Seconds;
        capacity=span*1e7*Environment.ProcessorCount;
        cpuLabel.Text="全机 CPU   "+Metric(current.Total,7).ToString("0.0")+"%";
        data=Kind==0?current.Rows:current.Details.Where(u=>u.Kind==Kind).ToList();
        cards.Invalidate(); RenderRows();
    }
    void RestoreForError() { Show(); WindowState=FormWindowState.Normal; }
    void SwitchRange() {
        current=null; history=null; cpuLabel.Text=""; capacity=0;
        hint.Text="";
        cards.Empty=true; cards.Live=Live; cards.Frames=new Frame[0]; cards.Invalidate();
        span=1; data=new List<Usage>(); RenderRows(); Buttons();
        if(Live) UpdateDisplay(); else LoadHistory();
    }
    // 在 UI 线程拍下范围和页签状态，后台用独立的只读查询连接，避免占用采集线程。
    async void LoadHistory() {
        if(working || Live) return;
        working=true; Buttons(); hint.Text="正在读取本地历史记录…";
        int kind=Kind;
        bool at=Anchored;long point=bookmark;
        long end=Batch.Now, begin=end-minutes[range.SelectedIndex]*60000L;
        try {
            Batch b=await Task.Run(delegate {
                if(!File.Exists(file)) return new Batch {Rows=new List<Usage>(),Start=begin,End=end};
                using(Store s=new Store(file,false)) return at?s.At(point,kind):s.History(begin,end,kind);
            });
            if(closing) return;
            history=b; data=b.Rows; cards.Total=b.Total;
            capacity=b.Capacity;
            cpuLabel.Text=capacity>0?"平均 CPU   "+Metric(b.Total,7).ToString("0.0")+"%":"";
            cards.Empty=b.Count==0; cards.Span=span=1; cards.Invalidate(); RenderRows();
        } catch(Exception ex) { if(!closing) hint.Text="读取失败 · "+ex.Message; }
        finally { working=false; if(!closing) Buttons(); }
    }
    int Compare(Usage a,Usage b) {
        int c,k=keys[order];
        if(k==0) c=StringComparer.OrdinalIgnoreCase.Compare(a.Who.Name,b.Who.Name);
        else if(k==10) c=StringComparer.OrdinalIgnoreCase.Compare(a.Target,b.Target);
        else c=Metric(a,k).CompareTo(Metric(b,k));
        if(c==0) return a.Who.Pid.CompareTo(b.Who.Pid);
        return desc?-c:c;
    }
    // 先按进程或目标过滤，再选择是否合并同名进程。顶部全机统计不受筛选影响。
    void RenderRows() {
        string find=filter.Text.Trim();
        List<Usage> rows=new List<Usage>();
        Dictionary<string,Usage> merged=new Dictionary<string,Usage>(StringComparer.OrdinalIgnoreCase);
        foreach(Usage u in data) {
            if(page==4 && u.Frames==0) continue;
            if(!Store.Match(u.Who.Name,u.Who.Pid,find) && (Kind==0 || u.Target.IndexOf(find,StringComparison.OrdinalIgnoreCase)<0)) continue;
            if(!combine.Checked || !combine.Enabled) rows.Add(u);
            else {
                Usage sum;
                if(!merged.TryGetValue(u.Who.Name,out sum)) {
                    merged[u.Who.Name]=sum=new Usage(new Identity(-1,u.Who.Name,u.Who.Key)); rows.Add(sum);
                }
                sum.Add(u);
            }
        }
        rows.Sort(Compare); view=rows;
        if(grid.RowCount!=rows.Count) grid.RowCount=rows.Count;
        grid.ClearSelection();
        foreach(DataGridViewColumn col in grid.Columns) col.HeaderCell.SortGlyphDirection=col.Index==order?(desc?SortOrder.Descending:SortOrder.Ascending):SortOrder.None;
        grid.Invalidate();
        string count=view.Count+" 行";
        string info=new[]{"按列排序，双击进程筛选 PID","物理 I/O 响应时间 · 毫秒","双击查看完整路径 · 未解析项仍计入总量","TCP / UDP · 收发按对端归集 · 双击查看","DXGI / D3D9 提交间隔 · 实时双击进程查看逐帧快照"}[page];
        if(!Live && (page==1 || page==4)) info="双击峰值时间，查看同一时段的各项活动";
        if(Live) hint.Text=recorder==null?"采集已停止，点击「开始采集」查看实时活动。":current==null?"正在等待 ETW 事件…":
             "实时    "+current.Time.ToString("HH:mm:ss")+"    ·    "+count+"    |    "+info;
        else if(history!=null) {
            hint.Text=history.Count==0?"此范围暂无已保存的记录。首次保存约需 1 分钟，点击「刷新」重查。":
                "截至 "+LocalTime(history.Last)+"    ·    "+history.Count+" 个周期    ·    "+count+
                (Kind>0?"    ·    含明细 "+history.DetailCount+" 个周期":"")+
                "    |    "+(history.Limited?"仅展示用量前 2 万行，导出包含全部":info);
            if(Anchored) {
                hint.Text=history.Count==0?LocalTime(bookmark)+" 没有已保存的周期，可能尚未写入或当时未采集。":
                    LocalTime(history.First)+" – "+LocalTime(history.Last)+"    ·    "+count+
                    (Kind>0 && history.DetailCount==0?"    ·    该周期无保留明细":"    |    "+info);
            }
            if(history.Lost+history.Buffers+history.Bad>0)
                hint.Text="丢失事件 "+history.Lost+" / 缓冲区 "+history.Buffers+" / 解析异常 "+history.Bad+"    "+hint.Text;
        }
        if(Live && Kind>0 && Program.Private && recorder!=null) hint.Text="当前为 --private 模式，不采集文件路径和网络对端。";
        if(page==4 && !Anchored && data.Count>0 && rows.Count==0 && find.Length==0) hint.Text="此周期没有匹配的 DXGI / D3D9 提交间隔。可在实时模式查看逐帧快照。";
    }
    async void Export() {
        if(history==null || exporting) return;
        long start=history.Start,end=history.End;
        int category=Kind; bool graphics=page==4;
        string query=filter.Text.Trim(), path;
        using(SaveFileDialog dialog=new SaveFileDialog {Filter="CSV 表格 (*.csv)|*.csv",DefaultExt="csv",
            FileName="FlowScope2-"+new[]{"Process","Disk","Files","Peers","Frames"}[page]+"-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".csv",OverwritePrompt=true}) {
            if(dialog.ShowDialog(this)!=DialogResult.OK) return;
            path=dialog.FileName;
        }
        if(!path.EndsWith(".csv",StringComparison.OrdinalIgnoreCase)) { MessageBox.Show("文件名须以 .csv 结尾"); return; }
        exporting=true; Buttons();
        try {
            await Task.Run(delegate { using(Store s=new Store(file,false)) s.Export(path,start,end,query,category,graphics); });
            if(!closing) MessageBox.Show(this,"已导出逐周期明细\r\n"+path,"FlowScope");
        } catch(Exception ex) { if(!closing) MessageBox.Show(this,"导出失败 · "+ex.Message,"FlowScope"); }
        finally { exporting=false; if(!closing) Buttons(); }
    }
    bool closing;
    protected override void OnFormClosing(FormClosingEventArgs e) {
        if(exporting && e.CloseReason==CloseReason.UserClosing) {e.Cancel=true;MessageBox.Show(this,"正在导出，请稍后关闭。");return;}
        closing=true; timer.Stop(); tray.Visible=false; Stop();
        base.OnFormClosing(e);
    }
    protected override void Dispose(bool disposing) {
        if(disposing) {
            if(recorder!=null) recorder.Dispose();
            timer.Dispose(); tip.Dispose(); tray.Dispose();
        }
        base.Dispose(disposing);
    }
}
}
