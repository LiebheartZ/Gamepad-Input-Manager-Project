$sig = @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class Di {
    [DllImport("setupapi.dll", SetLastError=true)] public static extern IntPtr SetupDiGetClassDevs(IntPtr g, IntPtr e, IntPtr p, uint f);
    [DllImport("setupapi.dll", SetLastError=true)] public static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, IntPtr g, uint i, ref SP_IFACE_DATA id);
    [DllImport("setupapi.dll", EntryPoint="SetupDiGetDeviceInterfaceDetailW", SetLastError=true)] public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_IFACE_DATA id, IntPtr det, uint size, out uint req, IntPtr di);
    [DllImport("setupapi.dll")] public static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [StructLayout(LayoutKind.Sequential)] public struct SP_IFACE_DATA { public int cbSize; public Guid g; public int f; public IntPtr r; }
}
'@
Add-Type -TypeDefinition $sig -ReferencedAssemblies System
$guid = [Guid]'4D1E55B2-F16F-11CF-88CB-001111000030'
$gp = [Runtime.InteropServices.Marshal]::AllocHGlobal(16)
[Runtime.InteropServices.Marshal]::StructureToPtr($guid, $gp, $false)
$set = [Di]::SetupDiGetClassDevs($gp, [IntPtr]::Zero, [IntPtr]::Zero, 0x12)
if ($set -eq [IntPtr]::Zero -or $set -eq [IntPtr]::new(-1)) { Write-Output "SetupDiGetClassDevs failed"; exit }
$id = New-Object Di+SP_IFACE_DATA
$id.cbSize = [Runtime.InteropServices.Marshal]::SizeOf([type][Di+SP_IFACE_DATA])
for ($i=0; $i -lt 500; $i++) {
    if (-not [Di]::SetupDiEnumDeviceInterfaces($set, [IntPtr]::Zero, $gp, [uint32]$i, [ref]$id)) { break }
    [Di]::SetupDiGetDeviceInterfaceDetail($set, [ref]$id, [IntPtr]::Zero, 0, [ref]$null, [IntPtr]::Zero) | Out-Null
}
# simpler: use required size approach
Write-Output "enum ok, now paths:"
for ($i=0; $i -lt 500; $i++) {
    $ok = [Di]::SetupDiEnumDeviceInterfaces($set, [IntPtr]::Zero, $gp, [uint32]$i, [ref]$id)
    if (-not $ok) { break }
    $req = 0
    [Di]::SetupDiGetDeviceInterfaceDetail($set, [ref]$id, [IntPtr]::Zero, 0, [ref]$req, [IntPtr]::Zero) | Out-Null
    if ($req -eq 0) { continue }
    $buf = [Runtime.InteropServices.Marshal]::AllocHGlobal($req)
    [Runtime.InteropServices.Marshal]::WriteInt32($buf, 8)
    if ([Di]::SetupDiGetDeviceInterfaceDetail($set, [ref]$id, $buf, $req, [ref]$req, [IntPtr]::Zero)) {
        $path = [Runtime.InteropServices.Marshal]::PtrToStringUni([IntPtr]::Add($buf, 8))
        if ($path -match '045E|HIDMAESTRO|054C') { Write-Output $path }
    }
    [Runtime.InteropServices.Marshal]::FreeHGlobal($buf)
}
[Di]::SetupDiDestroyDeviceInfoList($set) | Out-Null
[Runtime.InteropServices.Marshal]::FreeHGlobal($gp)
