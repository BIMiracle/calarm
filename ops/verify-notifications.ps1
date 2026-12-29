param([string]$ApplicationId='Calarm.Desktop_f8nxpv0fjx888!App')
$ErrorActionPreference='Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
[ComImport,Guid("2e941141-7f97-4756-ba1d-9decde894a3d"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ICalarmActivationManager {
  int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)]string app,[MarshalAs(UnmanagedType.LPWStr)]string args,uint options,out uint pid);
  int ActivateForFile(IntPtr a,IntPtr b,IntPtr c,out uint pid);
  int ActivateForProtocol(IntPtr a,IntPtr b,out uint pid);
}
public static class CalarmActivation {
  public static uint Start(string app,string args) {
    var type=Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
    var manager=(ICalarmActivationManager)Activator.CreateInstance(type);
    uint pid;Marshal.ThrowExceptionForHR(manager.ActivateApplication(app,args,0,out pid));return pid;
  }
}
'@
$taskProbeRoot=Join-Path $env:LOCALAPPDATA 'Packages\Calarm.Desktop_f8nxpv0fjx888\LocalState'
foreach($taskMode in @('add','verify')){
    $taskResultFile=Join-Path $taskProbeRoot "notification-probe-$taskMode.json"
    if(Test-Path -LiteralPath $taskResultFile){Remove-Item -LiteralPath $taskResultFile}
    $taskProcessId=[CalarmActivation]::Start($ApplicationId,"--notification-probe $taskMode")
    $taskProcess=Get-Process -Id $taskProcessId -ErrorAction SilentlyContinue
    if($taskProcess){if(-not $taskProcess.WaitForExit(20000)){throw 'Notification probe did not exit'}}
    if(-not (Test-Path -LiteralPath $taskResultFile)){throw "Probe did not create $taskResultFile"}
    $taskResult=Get-Content -LiteralPath $taskResultFile -Raw | ConvertFrom-Json
    if(-not $taskResult.passed){throw "Notification $taskMode probe failed"}
    $taskResult | ConvertTo-Json -Compress
}
