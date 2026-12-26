using System;using System.Runtime.InteropServices;
public static class Dpi{
[StructLayout(LayoutKind.Sequential)]struct H{public int type;public int size;public uint lo;public int hi;public uint id;}
[StructLayout(LayoutKind.Sequential)]struct G{public H h;public int min,cur,max;}
[StructLayout(LayoutKind.Sequential)]struct S{public H h;public int rel;}
[DllImport("user32.dll")]static extern int GetDisplayConfigBufferSizes(uint f,out uint p,out uint m);
[DllImport("user32.dll")]static extern int QueryDisplayConfig(uint f,ref uint p,byte[] pa,ref uint m,byte[] ma,IntPtr z);
[DllImport("user32.dll")]static extern int DisplayConfigGetDeviceInfo(ref G g);
[DllImport("user32.dll")]static extern int DisplayConfigSetDeviceInfo(ref S s);
[DllImport("user32.dll")]public static extern bool SetProcessDpiAwarenessContext(IntPtr c);
[DllImport("user32.dll")]public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);
public static string Set(int steps){uint p,m;GetDisplayConfigBufferSizes(2,out p,out m);var pa=new byte[p*72];var ma=new byte[m*64];int r=QueryDisplayConfig(2,ref p,pa,ref m,ma,IntPtr.Zero);if(r!=0)return "query "+r;
uint lo=BitConverter.ToUInt32(pa,0);int hi=BitConverter.ToInt32(pa,4);uint id=BitConverter.ToUInt32(pa,8);
var g=new G();g.h.type=-3;g.h.size=Marshal.SizeOf<G>();g.h.lo=lo;g.h.hi=hi;g.h.id=id;int a=DisplayConfigGetDeviceInfo(ref g);
var s=new S();s.h=g.h;s.h.type=-4;s.h.size=Marshal.SizeOf<S>();s.rel=g.min+steps;int b=DisplayConfigSetDeviceInfo(ref s);return $"get={a} min={g.min} cur={g.cur} max={g.max} set={b}";}}
