using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
namespace FlowScope {
// 构建期工具把多种尺寸的 PNG 写入同一个 ICO。最终程序内嵌图标，不需要额外资源文件。
internal class IconBuilder {
    static void Main(string[] args) {
        int[] sizes={16,24,32,48,64,128,256};
        using(BinaryWriter w=new BinaryWriter(File.Create(args[0]))) {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int next=6+16*sizes.Length;
            foreach(int n in sizes) using(Bitmap bitmap=new Bitmap(n,n)) using(MemoryStream png=new MemoryStream()) {
                using(Graphics g=Graphics.FromImage(bitmap)) Design.IconMark(g,n/64f);
                bitmap.Save(png,ImageFormat.Png);
                w.Write((byte)n); w.Write((byte)n); w.Write((short)0);
                w.Write((short)1); w.Write((short)32); w.Write((int)png.Length); w.Write(next);
                long pos=w.BaseStream.Position; w.BaseStream.Position=next;
                w.Write(png.ToArray()); next+=(int)png.Length; w.BaseStream.Position=pos;
            }
        }
    }
}
}
