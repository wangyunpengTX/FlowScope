using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FlowScope {
internal static class Design {
    public static readonly Color Ink=Color.FromArgb(22,39,62), Muted=Color.FromArgb(82,103,127),
        Paper=Color.FromArgb(243,246,250), Line=Color.FromArgb(223,230,238),
        Brand=Color.FromArgb(24,92,196), Green=Color.FromArgb(11,126,97), Warning=Color.FromArgb(178,72,16);
    public static readonly Color[] Colors={ Color.FromArgb(33,100,206), Color.FromArgb(123,76,191), Color.FromArgb(4,134,112), Color.FromArgb(192,91,29) };
    public static readonly string[] Labels={"磁盘读取","磁盘写入","网络接收","网络发送"};
    static readonly string[] units={"B","KiB","MiB","GiB","TiB","PiB"};
    public static string Size(double n,bool rate) {
        int i=0;
        while(n>=1024 && i<units.Length-1) { n/=1024; i++; }
        return n.ToString(i==0 || n>=100 ? "0" : (n>=10 ? "0.0" : "0.00"))+" "+units[i]+(rate?"/s":"");
    }
    public static Font Font(float size,bool bold) { return new Font("Microsoft YaHei UI",size,bold ? FontStyle.Bold : FontStyle.Regular,GraphicsUnit.Point); }
    public static void IconMark(Graphics g,float scale) {
        g.SmoothingMode=SmoothingMode.AntiAlias;
        g.ScaleTransform(scale,scale);
        using(Brush b=new SolidBrush(Brand)) g.FillEllipse(b,0,0,64,64);
        using(Pen p=new Pen(Color.White,5)) {
            p.LineJoin=LineJoin.Round; p.StartCap=LineCap.Round; p.EndCap=LineCap.Round;
            g.DrawLines(p,new Point[]{new Point(9,34),new Point(20,34),new Point(27,18),new Point(36,47),new Point(44,29),new Point(54,29)});
        }
        g.ResetTransform();
    }
}
// 每张卡片使用各自的峰值缩放曲线。不同卡片间比较吞吐量应看数值与单位。
internal sealed class Cards : Control {
    public Usage Total=new Usage(null);
    public Frame[] Frames=new Frame[0];
    public double Span=1;
    public bool Live=true;
    public bool Empty=true;
    readonly Font label=Design.Font(9.5f,true),number=Design.Font(16,true),note=Design.Font(8.5f,false);
    public Cards() { DoubleBuffered=true; ResizeRedraw=true; BackColor=Design.Paper; }
    protected override void Dispose(bool disposing) {
        if(disposing) { label.Dispose(); number.Dispose(); note.Dispose(); }
        base.Dispose(disposing);
    }
    protected override void OnPaint(PaintEventArgs e) {
        Graphics g=e.Graphics;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        float z=g.DpiX/96f;
        int pad=(int)(14*z),gap=(int)(12*z), w=(Width-3*gap)/4;
        for(int i=0;i<4;i++) {
            int left=i*(w+gap);
            Color c=Design.Colors[i];
            g.FillRectangle(Brushes.White,left,0,w,Height);
            using(Pen edge=new Pen(Design.Line)) g.DrawRectangle(edge,left,0,w-1,Height-1);
            using(Brush b=new SolidBrush(c)) g.FillRectangle(b,left+pad,(int)(15*z),(int)(4*z),(int)(14*z));
            TextRenderer.DrawText(g,Design.Labels[i],label,new Point(left+pad+(int)(9*z),(int)(11*z)),c);
            string value=Empty ? "—" : Design.Size(Total.Bytes[i]/Span,Live);
            TextRenderer.DrawText(g,value,number,new Point(left+pad-3,(int)(33*z)),Design.Ink);
            int y=Height-(int)(12*z);
            if(!Live) {
                TextRenderer.DrawText(g,Empty ? "暂无记录" : Total.Bytes[i].ToString("N0")+" 字节",note,new Point(left+pad-2,y-(int)(20*z)),Design.Muted);
                continue;
            }
            int width=w-2*pad;
            using(Pen line=new Pen(Design.Line)) g.DrawLine(line,left+pad,y,left+pad+width,y);
            if(Frames.Length==0) continue;
            double peak=1;
            foreach(Frame f in Frames) peak=Math.Max(peak,f.Total.Bytes[i]/f.Seconds);
            PointF[] pts=new PointF[Recorder.Points];
            for(int j=0;j<pts.Length;j++) {
                int index=j+Frames.Length-pts.Length;
                double ratio=index<0?0:Frames[index].Total.Bytes[i]/Frames[index].Seconds/peak;
                pts[j]=new PointF(left+pad+width*j/(pts.Length-1f),y-(float)(ratio*27*z));
            }
            using(GraphicsPath path=new GraphicsPath()) {
                path.AddLines(pts); path.AddLine(pts[pts.Length-1],new PointF(left+pad+width,y));
                path.AddLine(left+pad+width,y,left+pad,y); path.CloseFigure();
                using(Brush fill=new SolidBrush(Color.FromArgb(26,c))) g.FillPath(fill,path);
            }
            using(Pen line=new Pen(c,1.7f*z)) { line.LineJoin=LineJoin.Round; g.DrawLines(line,pts); }
        }
    }
}
internal sealed class Grid : DataGridView {
    public Grid() { DoubleBuffered=true; }
}
}
