Add-Type @'
using System;using System.Runtime.InteropServices;public static class K{[DllImport("user32.dll")]public static extern bool RegisterHotKey(IntPtr h,int i,uint m,uint v);}
'@
$ok=[K]::RegisterHotKey([IntPtr]::Zero,1,3,0x4e);Set-Content held.txt "$ok";Start-Sleep 300
