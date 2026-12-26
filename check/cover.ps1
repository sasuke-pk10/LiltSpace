Add-Type -TypeDefinition (Get-Content check/dpi.cs -Raw)
[Dpi]::SetProcessDpiAwarenessContext([IntPtr](-4))|Out-Null;[Dpi]::SetThreadDpiAwarenessContext([IntPtr](-4))|Out-Null
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
# 壁紙と同じ絵の最背面ウィンドウで、撮影機の透かし表示を隠す
Add-Type -ReferencedAssemblies System.Windows.Forms,System.Drawing,System.Windows.Forms.Primitives,System.ComponentModel.Primitives,System.Drawing.Common,System.Drawing.Primitives @'
using System;using System.Drawing;using System.Windows.Forms;using System.Runtime.InteropServices;
public class Cover:Form{[StructLayout(LayoutKind.Sequential)]struct WP{public IntPtr h,after;public int x,y,cx,cy;public uint f;}
protected override CreateParams CreateParams{get{var c=base.CreateParams;c.ExStyle|=0x80|0x08000000;c.Style=unchecked((int)0x80000000);return c;}}
protected override bool ShowWithoutActivation{get{return true;}}
protected override void WndProc(ref Message m){if(m.Msg==0x46){var p=Marshal.PtrToStructure<WP>(m.LParam);p.after=(IntPtr)1;p.f&=~4u;Marshal.StructureToPtr(p,m.LParam,false);}base.WndProc(ref m);}}
'@
$b=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds;$path=(Get-ItemProperty 'HKCU:\Control Panel\Desktop').WallPaper
if(-not $path -or -not(Test-Path $path)){$path="$env:APPDATA\Microsoft\Windows\Themes\TranscodedWallpaper"}
$src=[System.Drawing.Image]::FromFile($path);$k=[Math]::Max($b.Width/$src.Width,$b.Height/$src.Height);$m=New-Object System.Drawing.Bitmap $b.Width,$b.Height
$g=[System.Drawing.Graphics]::FromImage($m);$g.InterpolationMode='HighQualityBicubic';$g.PixelOffsetMode='HighQuality';$cw=$src.Width*$k;$ch=$src.Height*$k
$g.DrawImage($src,[single](($b.Width-$cw)/2),[single](($b.Height-$ch)/3),[single]$cw,[single]$ch);$g.Dispose()
$f=New-Object Cover;$f.FormBorderStyle='None';$f.ShowInTaskbar=$false;$f.StartPosition='Manual';$f.AutoScaleMode='None';$f.Bounds=$b;$f.BackgroundImage=$m;$f.BackgroundImageLayout='None'
[System.Windows.Forms.Application]::Run($f)
