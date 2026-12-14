using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
namespace FlowScope {
// 冻结打开窗口时的样本，按交换链独立统计。查看和导出的样本范围保持一致。
internal sealed class FrameInspector:Form {
    readonly FrameSample[][] groups;
    readonly ComboBox selector=new ComboBox {DropDownStyle=ComboBoxStyle.DropDownList};
    readonly Label summary=new Label(),foot=new Label();
    readonly Button save=new Button {Text="导出逐帧 CSV"};
    readonly Plot chart=new Plot();
    readonly Grid grid=new Grid();
    readonly float scale;
    int P(int n) {return (int)Math.Round(n*scale);}
    public FrameInspector(FrameSample[] samples,string query) {
        Text="FlowScope 2   ·   逐帧快照"; StartPosition=FormStartPosition.CenterParent;
        using(Graphics g=CreateGraphics()) scale=g.DpiX/96f;
        AutoScaleMode=AutoScaleMode.None;
        Font=Design.Font(9.5f,false);BackColor=Design.Paper;ForeColor=Design.Ink;
        MinimumSize=new Size(P(720),P(520));ClientSize=new Size(P(890),P(602));
        groups=samples.Where(f=>f.When>=DateTime.UtcNow.AddMinutes(-2).ToFileTimeUtc())
            .GroupBy(f=>f.Stream).OrderByDescending(g=>g.Count()).Select(g=>g.ToArray()).ToArray();
        int chosen=0;bool found=false;
        for(int i=0;i<groups.Length;i++) {
            FrameSample x=groups[i][0];
            selector.Items.Add(x.Who.Name+"   /   PID "+x.Who.Pid+"   ·   交换链 "+x.Stream+"   ·   "+groups[i].Length+" 个间隔");
            if(!found && Store.Match(x.Who.Name,x.Who.Pid,query)) {chosen=i;found=true;}
        }
        summary.Font=Design.Font(10,true);summary.TextAlign=ContentAlignment.MiddleLeft;
        foot.ForeColor=Design.Muted;foot.TextAlign=ContentAlignment.MiddleLeft;
        foot.Text="最近 120 秒快照 · 最多 60,000 条 · 橙色为超过 33.333 ms 的间隔 · 下表列出最长的 50 个间隔";
        save.FlatStyle=FlatStyle.Flat;save.BackColor=Design.Brand;save.ForeColor=Color.White;save.FlatAppearance.BorderSize=0;
        save.Click+=delegate {Save();};
        grid.AllowUserToAddRows=grid.AllowUserToDeleteRows=grid.AllowUserToResizeRows=false;
        grid.ReadOnly=true;grid.RowHeadersVisible=false;grid.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;
        grid.SelectionMode=DataGridViewSelectionMode.FullRowSelect;grid.MultiSelect=false;
        grid.BackgroundColor=Color.White;grid.BorderStyle=BorderStyle.None;grid.GridColor=Design.Line;
        grid.RowTemplate.Height=P(29);grid.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersHeight=P(31);grid.EnableHeadersVisualStyles=false;
        grid.ColumnHeadersDefaultCellStyle.BackColor=Color.FromArgb(229,236,245);
        grid.DefaultCellStyle.Padding=new Padding(P(6),0,0,0);
        grid.Columns.Add("end","提交时间（本地）");grid.Columns.Add("time","间隔（ms）");grid.Columns.Add("idx","样本序号");
        foreach(DataGridViewColumn col in grid.Columns) col.SortMode=DataGridViewColumnSortMode.NotSortable;
        Controls.AddRange(new Control[]{selector,summary,chart,grid,save,foot});
        Resize+=delegate {LayoutView();};LayoutView();
        selector.SelectedIndexChanged+=delegate {RefreshValues();};
        if(groups.Length>0) selector.SelectedIndex=chosen;
        else {save.Enabled=false;summary.Text="没有最近的帧数据，请运行支持 DXGI 或 D3D9 的应用再打开快照。";}
    }
    void LayoutView() {
        int pad=P(18),right=ClientSize.Width-pad;
        selector.SetBounds(pad,P(21),right-pad-P(155),P(30));save.SetBounds(right-P(140),P(15),P(140),P(35));
        summary.SetBounds(pad,P(56),right-pad,P(34));chart.SetBounds(pad,P(96),right-pad,P(176));
        grid.SetBounds(pad,P(288),right-pad,Math.Max(P(100),ClientSize.Height-P(339)));
        foot.SetBounds(pad,ClientSize.Height-P(45),right-pad,P(38));
    }
    void RefreshValues() {
        FrameSample[] items=groups[selector.SelectedIndex];
        long[] times=items.Select(x=>x.Us).OrderBy(x=>x).ToArray();
        // 按最近秩法取第 99 百分位，从 1 起算的秩需转换为从 0 起算的数组下标。
        int p99=(int)Math.Ceiling(.99*times.Length)-1;
        double avg=times.Average()/1000;
        summary.Text=String.Format("提交 {0:0.0} FPS     ·     平均 {1:0.00} ms     ·     P99 {2:0.00} ms     ·     最长 {3:0.00} ms     ·     慢帧 {4}",
              1000/avg,avg,times[p99]/1000.0,times.Last()/1000.0,times.Count(t=>t>33333));
        chart.Data=items; chart.Invalidate();
        grid.Rows.Clear();
        foreach(int i in Enumerable.Range(0,items.Length).OrderByDescending(j=>items[j].Us).Take(50)) {
            int row=grid.Rows.Add(DateTime.FromFileTimeUtc(items[i].When).ToLocalTime().ToString("MM-dd HH:mm:ss.fff"),
                (items[i].Us/1000.0).ToString("0.000"),i+1);
            if(items[i].Us>33333) grid.Rows[row].Cells[1].Style.ForeColor=Design.Warning;
        }
        grid.ClearSelection();
    }
    void Save() {
        using(SaveFileDialog dialog=new SaveFileDialog {Filter="CSV 表格 (*.csv)|*.csv",DefaultExt="csv",
            FileName="FlowScope2-FrameTimes-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".csv",OverwritePrompt=true}) {
            if(dialog.ShowDialog(this)!=DialogResult.OK) return;
            if(!dialog.FileName.EndsWith(".csv",StringComparison.OrdinalIgnoreCase)) {MessageBox.Show(this,"请选择 .csv 文件");return;}
            try {Store.ExportFrames(dialog.FileName,groups[selector.SelectedIndex],"");}
            catch(Exception ex) {MessageBox.Show(this,ex.Message);}
        }
    }
    internal sealed class Plot:Control {
        public FrameSample[] Data;
        public Plot(){DoubleBuffered=true;ResizeRedraw=true;BackColor=Color.White;}
        protected override void OnPaint(PaintEventArgs e) {
            if(Data==null || Data.Length==0) return;
            Graphics g=e.Graphics; float z=g.DpiX/96f;
            int x=(int)(63*z),y=(int)(16*z),w=Width-x-(int)(18*z),h=Height-y-(int)(36*z);
            if(w<=0 || h<=0) return;
            double max=Math.Max(50000,Data.Max(p=>p.Us));
            long first=Data[0].When,last=Data[Data.Length-1].When,span=Math.Max(1,last-first);
            for(int i=0;i<=3;i++){
                int yy=y+h-h*i/3;
                using(Pen p=new Pen(Design.Line)) g.DrawLine(p,x,yy,x+w,yy);
                string mark=(max/1000*i/3).ToString("0.#");
                TextRenderer.DrawText(g,mark,Font,new Rectangle(0,yy-Font.Height/2,x-6,Font.Height+3),Design.Muted,TextFormatFlags.Right);
            }
            // 一个像素列可能包含多帧。保留最长间隔，避免短暂卡顿被平均值掩盖。
            long[] columns=new long[w];
            foreach(FrameSample f in Data) {
                int i=(int)((f.When-first)*(w-1)/span);
                columns[i]=Math.Max(columns[i],f.Us);
            }
            using(Pen fast=new Pen(Design.Brand)) using(Pen slow=new Pen(Design.Warning)) {
                for(int i=0;i<w;i++) if(columns[i]>0) g.DrawLine(columns[i]>33333?slow:fast,x+i,y+h,x+i,y+h-(float)(columns[i]*h/max));
            }
            string a=DateTime.FromFileTimeUtc(first).ToLocalTime().ToString("HH:mm:ss.fff");
            string b=DateTime.FromFileTimeUtc(last).ToLocalTime().ToString("HH:mm:ss.fff");
            TextRenderer.DrawText(g,a,Font,new Point(x,y+h+5),Design.Muted);
            TextRenderer.DrawText(g,b,Font,new Point(x+w-TextRenderer.MeasureText(b,Font).Width,y+h+5),Design.Muted);
            TextRenderer.DrawText(g,"帧间隔（ms）",Font,new Point(x+w/2-(int)(45*z),y+h+5),Design.Muted);
        }
    }
}
}
