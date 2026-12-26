$ErrorActionPreference='Stop'
Add-Type -TypeDefinition (Get-Content check/dpi.cs -Raw)
[Dpi]::SetProcessDpiAwarenessContext([IntPtr](-4))|Out-Null;[Dpi]::SetThreadDpiAwarenessContext([IntPtr](-4))|Out-Null
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
Add-Type @'
using System;using System.Text;using System.Collections.Generic;using System.Runtime.InteropServices;
public static class U{[StructLayout(LayoutKind.Sequential)]public struct R{public int L,T,Ri,B;}[StructLayout(LayoutKind.Sequential)]public struct PT{public int X,Y;}
[DllImport("user32.dll")]static extern void keybd_event(byte k,byte s,uint f,UIntPtr e);[DllImport("user32.dll")]public static extern bool SetCursorPos(int x,int y);[DllImport("user32.dll")]static extern void mouse_event(uint f,int x,int y,uint d,UIntPtr e);
[DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetWindowText(IntPtr h,StringBuilder s,int n);[DllImport("user32.dll")]public static extern bool ShowWindow(IntPtr h,int c);delegate bool P(IntPtr h,IntPtr l);[DllImport("user32.dll")]static extern bool EnumWindows(P p,IntPtr l);
[DllImport("user32.dll")]public static extern bool IsWindowVisible(IntPtr h);[DllImport("user32.dll")]public static extern bool IsIconic(IntPtr h);[DllImport("user32.dll")]public static extern bool GetWindowRect(IntPtr h,out R r);[DllImport("user32.dll")]public static extern uint GetDpiForWindow(IntPtr h);
[DllImport("user32.dll")]public static extern bool SetWindowPos(IntPtr h,IntPtr a,int x,int y,int w,int c,uint f);[DllImport("user32.dll")]public static extern IntPtr GetForegroundWindow();[DllImport("user32.dll")]static extern IntPtr WindowFromPoint(PT p);[DllImport("user32.dll")]static extern IntPtr GetAncestor(IntPtr h,uint f);
[DllImport("user32.dll",CharSet=CharSet.Unicode)]public static extern IntPtr FindWindow(string c,string t);[DllImport("user32.dll")]public static extern int GetSystemMetrics(int i);[DllImport("user32.dll")]public static extern bool PostMessageW(IntPtr h,uint m,IntPtr w,IntPtr l);
public static string Title(IntPtr h){var s=new StringBuilder(256);GetWindowText(h,s,256);return s.ToString();}
public static string At(int x,int y){return Title(GetAncestor(WindowFromPoint(new PT{X=x,Y=y}),2));}
public static List<KeyValuePair<IntPtr,string>> Wins(){var r=new List<KeyValuePair<IntPtr,string>>();EnumWindows((h,l)=>{var s=Title(h);if(IsWindowVisible(h)&&s.Length>0)r.Add(new KeyValuePair<IntPtr,string>(h,s));return true;},IntPtr.Zero);return r;}
static uint E(byte x){return x>=0x21&&x<=0x2e?1u:0u;}
public static void Hold(params byte[] k){foreach(var x in k){keybd_event(x,0,E(x),UIntPtr.Zero);System.Threading.Thread.Sleep(15);}}
public static void Free(params byte[] k){for(int i=k.Length-1;i>=0;i--)keybd_event(k[i],0,E(k[i])|2u,UIntPtr.Zero);}
public static void Key(params byte[] k){Hold(k);System.Threading.Thread.Sleep(60);Free(k);}
public static void Click(int x,int y){SetCursorPos(x,y);System.Threading.Thread.Sleep(120);mouse_event(2,0,0,0,UIntPtr.Zero);System.Threading.Thread.Sleep(60);mouse_event(4,0,0,0,UIntPtr.Zero);}}
public static class An{[DllImport("user32.dll")]static extern bool SystemParametersInfoW(uint a,uint b,IntPtr v,uint f);public static bool Set(bool on){return SystemParametersInfoW(0x1043,0,(IntPtr)(on?1:0),3);}}
'@
$out="$PWD/out";New-Item -ItemType Directory out -Force|Out-Null;$script:bad=0
$adv='HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced'
Set-ItemProperty $adv HideIcons 1;Set-ItemProperty $adv ShowTaskViewButton 0;Set-ItemProperty 'HKCU:\Control Panel\Desktop' PaintDesktopVersion 0
$se='HKCU:\Software\Microsoft\Windows\CurrentVersion\Search';if(-not(Test-Path $se)){New-Item $se|Out-Null};Set-ItemProperty $se SearchboxTaskbarMode 0
try{Set-DisplayResolution -Width 1920 -Height 1080 -Force}catch{"res: $_"};Start-Sleep 1
"dpi: $([Dpi]::Set([int]$env:DPI))";[An]::Set($true)|Out-Null
Stop-Process -Name explorer -Force;Start-Sleep 5;if(-not(Get-Process explorer -ea 0)){Start-Process explorer};Start-Sleep 4
foreach($w in [U]::Wins()){if($w.Value -match 'HostedComputeAgent|provisioner'){[U]::ShowWindow($w.Key,0)|Out-Null}}
$ScrW=[U]::GetSystemMetrics(0);$ScrH=[U]::GetSystemMetrics(1);"screen $ScrW x $ScrH"
$cap=New-Object System.Threading.Mutex($false,'LS_CAP')
function Grab{$m=New-Object System.Drawing.Bitmap ([U]::GetSystemMetrics(0)),([U]::GetSystemMetrics(1));$g=[System.Drawing.Graphics]::FromImage($m);try{[void]$cap.WaitOne()}catch{};$g.CopyFromScreen(0,0,0,0,$m.Size);$cap.ReleaseMutex();$g.Dispose();$m}
function Shot($n){$m=Grab;$m.Save("$out/$n.png");$m.Dispose()}
function Burst($n,$ms,$act){$fr=New-Object System.Collections.ArrayList;& $act;$sw=[Diagnostics.Stopwatch]::StartNew();while($sw.ElapsedMilliseconds -lt $ms){$t=$sw.ElapsedMilliseconds;[void]$fr.Add(@($t,(Grab)))};foreach($f in $fr){$f[1].Save(("$out/{0}-f{1:d4}.jpg" -f $n,[int]$f[0]),[System.Drawing.Imaging.ImageFormat]::Jpeg);$f[1].Dispose()}}
function Check($name,$ok,$info=''){if(-not $ok){$script:bad++};"$(if($ok){'合格'}else{'不合格'}) $name $info"}
Start-Process pwsh -ArgumentList '-NoProfile','-File','check/cover.ps1' -WindowStyle Hidden;Start-Sleep 3
$chrome="$env:ProgramFiles\Google\Chrome\Application\chrome.exe";$url='file:///'+("$PWD/check/app.html" -replace '\\','/');$titles=@{doc='旅のしおり';chat='チャット'};$H=@{}
function Open($k,$x,$y,$cw,$ch){Start-Process $chrome "--user-data-dir=$env:TEMP\ls-shots","--no-first-run","--no-default-browser-check","--disable-features=CalculateNativeWinOcclusion,Translate","--disable-sync","--app=$url#$k"
 for($i=0;$i -lt 60;$i++){$hw=[U]::Wins()|?{$_.Value -eq $titles[$k]}|select -First 1;if($hw){break};Start-Sleep -Milliseconds 200};if(-not $hw){throw "no window $k"};Start-Sleep -Milliseconds 500
 [U]::SetWindowPos($hw.Key,[IntPtr]::Zero,[int]($ScrW*$x),[int]($ScrH*$y),[int]($ScrW*$cw),[int]($ScrH*$ch),0x40)|Out-Null;$H[$k]=$hw.Key;Start-Sleep -Milliseconds 300}
Open doc 0.10 0.06 0.46 0.80;Open chat 0.46 0.16 0.34 0.66
function Card{$w=[U]::Wins()|?{$_.Value -eq 'LiltSpace Guide'}|select -First 1;if(-not $w){return $null};$r=New-Object U+R;[void][U]::GetWindowRect($w.Key,[ref]$r);$s=[U]::GetDpiForWindow($w.Key)/96.0;$p=[Math]::Ceiling(22.8*$s);[pscustomobject]@{H=$w.Key;S=$s;L=$r.L+$p;T=$r.T+$p;R=$r.Ri-$p;B=$r.B-$p}}
function WaitCard($on,$ms=8000){$sw=[Diagnostics.Stopwatch]::StartNew();while($sw.ElapsedMilliseconds -lt $ms){if([bool](Card) -eq $on){return $true};Start-Sleep -Milliseconds 100};$false}
# right: カードの右端からボタンの中央まで、up: 下端から（どちらも 100% 表示での長さ）
function Press($right,$up){$c=Card;[U]::Click([int]($c.R-$right*$c.S),[int]($c.B-$up*$c.S))}
$demo={Press 65 32};$skip={Press 165 32};$start={Press 55 36};$skipHello={Press 145 36};$close={Press 48 36};$toSettings={Press 140 36}
function Start-App($a){if($a){$script:app=Start-Process app/LiltSpace.exe $a -PassThru}else{$script:app=Start-Process app/LiltSpace.exe -PassThru}}
function Ctl{[U]::FindWindow($null,'LiltSpace.MessageHost.Control')}
function Quit{[void][U]::PostMessageW((Ctl),0x10,[IntPtr]::Zero,[IntPtr]::Zero);$ok=$script:app.WaitForExit(8000);Start-Sleep -Milliseconds 500;$ok}
function Settings{[U]::Wins()|?{$_.Value -match '^LiltSpace' -and $_.Value -ne 'LiltSpace Guide'}|select -First 1}
function Shown($k){-not [U]::IsIconic($H[$k]) -and $(
 $r=New-Object U+R;[void][U]::GetWindowRect($H[$k],[ref]$r);$r.L -gt -5000 -and $r.L -lt 5000)}
function Both{(Shown doc) -and (Shown chat)}
function Tray{[U]::SetCursorPos($ScrW-160,$ScrH-30)|Out-Null;[void][U]::PostMessageW((Ctl),$TrayMsg,[IntPtr]1,[IntPtr]0x205);Start-Sleep -Milliseconds 700}
$TrayMsg=0x8001
$new=@(0x11,0x12,0x4e);$left=@(0x11,0x12,0x25);$right=@(0x11,0x12,0x27);$over=@(0x11,0x12,0x26);$del=@(0x11,0x12,0x57);$move=@(0x11,0x12,0x10,0x27)
function K($k){[U]::Key([byte[]]$k)}
[U]::SetCursorPos([int]($ScrW*0.62),[int]($ScrH*0.5))|Out-Null
switch($env:CASE){
'keys'{
 Start-App '--settings';Check '初回は --settings 付きでも案内が出る' (WaitCard $true);Start-Sleep -Milliseconds 1200;Check '設定画面は出ない' (-not (Settings)) "$((Settings).Value)";Shot '1-welcome'
 Burst '2-add' 1500 {K $new};Start-Sleep -Milliseconds 900;Shot '3-back'
 [U]::Hold([byte[]](0x11,0x12));Start-Sleep -Milliseconds 200;Shot '3-back-held';[U]::Free([byte[]](0x11,0x12));Start-Sleep -Milliseconds 100
 Burst '4-back' 1300 {K $left};Start-Sleep -Milliseconds 1100;Shot '5-move'
 K $move;Start-Sleep -Milliseconds 500;Shot '6-moved';Start-Sleep -Milliseconds 1200;Shot '7-see';Burst '8-see' 1300 {K $right};Start-Sleep -Milliseconds 1100;Shot '9-overview'
 Burst '10-open' 900 {K $over};Start-Sleep -Milliseconds 700;Shot '11-overview-open';$c=Card;Check '一覧の上にカードがある' ([U]::At([int](($c.L+$c.R)/2),[int](($c.T+$c.B)/2)) -eq 'LiltSpace Guide') ([U]::At([int](($c.L+$c.R)/2),[int](($c.T+$c.B)/2)))
 K $over;Start-Sleep -Milliseconds 900;Shot '12-remove';K $del;Start-Sleep -Milliseconds 500;Shot '13-removed';Start-Sleep -Milliseconds 1500;Shot '14-finished'
 & $close;Start-Sleep -Milliseconds 700;Check '閉じるで消える' (-not (Card));Check '2枚とも見えている' (Both);Check '終わっても設定画面は出ない' (-not (Settings))
 Check '正常に終了' (Quit);Start-App '--settings';Start-Sleep 4;Check '2回目は案内を出さない' (-not (Card));Check '2回目は設定画面' ([bool](Settings));Shot '15-second-launch'
}
'demo'{
 $fg0=[U]::GetForegroundWindow();Start-App;Check '引数なしでも案内が出る' (WaitCard $true);Start-Sleep -Milliseconds 1000;$fg1=[U]::GetForegroundWindow();Shot '1-welcome'
 & $start;Start-Sleep -Milliseconds 700;Check 'カードを押しても前面は変わらない' ([U]::GetForegroundWindow() -eq $fg1) "$([U]::Title($fg0)) → $([U]::Title($fg1)) → $([U]::Title([U]::GetForegroundWindow()))";Shot '2-add'
 foreach($n in 'add','back','move','see'){& $demo;Start-Sleep -Milliseconds 700;Shot "3-$n-done";Start-Sleep -Milliseconds 1300;Shot "3-$n-next"}
 & $demo;Start-Sleep -Milliseconds 1300;Shot '4-overview'
 $x=[int]($ScrW*0.5);$y=[int]($ScrH*0.93);[U]::Click($x,$y);Start-Sleep -Milliseconds 700;Shot '5-overview-clicked';$c=Card;Check '一覧を押してもカードが上' ([U]::At([int](($c.L+$c.R)/2),[int](($c.T+$c.B)/2)) -eq 'LiltSpace Guide')
 for($i=0;$i -lt 5;$i++){& $demo;Start-Sleep -Milliseconds 2200;Shot "6-rest-$i";$c=Card;if(($c.R-$c.L)/$c.S -gt 400){break}}
 Check '2枚とも見えている' (Both);& $toSettings;Start-Sleep 2;Check '設定が開く' ([bool](Settings));Check 'カードは消える' (-not (Card));Shot '7-settings'
 $st=(Settings).Key;[void][U]::PostMessageW($st,0x10,[IntPtr]::Zero,[IntPtr]::Zero);Start-Sleep 1
 Tray;Shot '8-tray';[U]::GetForegroundWindow()|Out-Null
}
'stop'{
 $hold=Start-Process pwsh -ArgumentList '-NoProfile','-Command',"Add-Type 'using System;using System.Runtime.InteropServices;public static class K{[DllImport(`"user32.dll`")]public static extern bool RegisterHotKey(IntPtr h,int i,uint m,uint v);}';[K]::RegisterHotKey([IntPtr]::Zero,1,3,0x4e);Start-Sleep 300" -WindowStyle Hidden -PassThru;Start-Sleep 4
 Start-App;Check '案内が出る' (WaitCard $true);Start-Sleep -Milliseconds 900;& $start;Start-Sleep -Milliseconds 700;Shot '1-key-taken';& $demo;Start-Sleep -Milliseconds 2000;Shot '2-after-demo'
 K $left;Start-Sleep -Milliseconds 2000;K $move;Start-Sleep -Milliseconds 700;Check '1枚は隠れた' (-not (Both));& $skip;Start-Sleep 2;Check 'スキップで2枚とも戻る' (Both);Check '設定が開く' ([bool](Settings));Check '設定が前面' ([U]::Title([U]::GetForegroundWindow()) -match 'LiltSpace') ([U]::Title([U]::GetForegroundWindow()));Shot '3-skipped'
 Stop-Process -Id $hold.Id -Force;[void][U]::PostMessageW((Settings).Key,0x10,[IntPtr]::Zero,[IntPtr]::Zero);Check '終了' (Quit)
 Remove-Item "$env:LOCALAPPDATA\LiltSpace\settings.json" -Force;Start-App '--settings';[void](WaitCard $true);Start-Sleep -Milliseconds 900
 K $new;Start-Sleep -Milliseconds 2300;K $left;Start-Sleep -Milliseconds 2300;K $move;Start-Sleep -Milliseconds 1700;Shot '4-before-change'
 Set-DisplayResolution -Width 1600 -Height 900 -Force;Start-Sleep 4;Shot '5-after-change';Check '画面が変わると2枚とも戻る' (Both);Check 'カードは残る' ([bool](Card))
 K $new;Start-Sleep -Milliseconds 2300;K $left;Start-Sleep -Milliseconds 2300;K $move;Start-Sleep -Milliseconds 1500;Shot '6-again';Check '途中で終了' (Quit);Check '終了しても2枚とも残る' (Both)
 [An]::Set($false)|Out-Null;Remove-Item "$env:LOCALAPPDATA\LiltSpace\settings.json" -Force;Start-App;[void](WaitCard $true);Start-Sleep 1;Shot '7-still-a';Start-Sleep -Milliseconds 900;Shot '7-still-b'
 & $skipHello;Start-Sleep 2;Check 'はじめの画面でもスキップできる' (-not (Card));Check '設定が開く' ([bool](Settings))
}}
Check 'アプリは動いている' (-not $script:app.HasExited)
"不合格 $($script:bad) 件";if(-not $script:app.HasExited){Stop-Process -Id $script:app.Id -Force}
if($script:bad){exit 1}
