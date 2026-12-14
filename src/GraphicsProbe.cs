using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
namespace FlowScope {
internal static class GraphicsProbe {
    // A private, hidden DXGI swap chain backed by the Windows software driver.
    [StructLayout(LayoutKind.Sequential)] struct Desc {
        public uint W,H,RatioNum,RatioDen,Format,Scan,Scaling,Samples,Quality,Usage,Count;
        public IntPtr Handle;
        public int Windowed,Effect,Flags;
    }
    [DllImport("d3d11.dll")] static extern int D3D11CreateDeviceAndSwapChain(IntPtr adapter,int driver,IntPtr software,uint flags,
        IntPtr levels,uint count,uint sdk,ref Desc desc,out IntPtr swap,out IntPtr device,out int selected,out IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Present(IntPtr self,uint sync,uint flags);
    // 隐藏交换链发起 50 次提交，中途人为延时一次，便于验证提交间隔和慢帧峰值。
    public static void Run() {
        using(Form f=new Form()) {
            Desc desc=new Desc{ W=64,H=64,RatioNum=60,RatioDen=1,Format=28,Samples=1,Usage=32,Count=2,Handle=f.Handle,Windowed=1,Effect=0 };
            int level;
            IntPtr device,chain,context;
            Marshal.ThrowExceptionForHR(D3D11CreateDeviceAndSwapChain(IntPtr.Zero,5,IntPtr.Zero,0,IntPtr.Zero,0,7,ref desc,out chain,out device,out level,out context));
            try {
                Present send=(Present)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(chain),8*IntPtr.Size),typeof(Present));
                for(int i=0;i<50;i++) {send(chain,0,0);Thread.Sleep(i==20?77:14);}
            } finally { Marshal.Release(context);Marshal.Release(chain);Marshal.Release(device); }
        }
    }
}
}
