using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dnf90.Launcher.Doctor;

// Exact property values are retained for drift checks; only set-like fields are
// normalized. The policy fingerprint includes identity, provenance and constraints.
internal sealed record DoctorFirewallRule(string Name,string Action,string Direction,bool Enabled,string Protocol,string Profiles,
    string LocalAddresses,string RemoteAddresses,string LocalPorts,string RemotePorts,string InterfaceTypes,string Interfaces,
    bool EdgeTraversal,string ApplicationName,string Grouping,string Description,string ServiceName,string IcmpTypesAndCodes,
    string EdgeTraversalOptions,string LocalUserAuthorizedList,string RemoteUserAuthorizedList,string RemoteMachineAuthorizedList,
    string LocalUserOwner,string SecureFlags,string Source)
{
    internal string Fingerprint => Trust.Digest(JsonSerializer.SerializeToUtf8Bytes(this,DoctorJson.Default.DoctorFirewallRule));
}
internal sealed record DoctorFirewallState(bool PolicyBlocked,DoctorFirewallRule[] Rules);
internal sealed record DoctorSystemRequest(string ExePath,string Operation="",DoctorFirewallRule? Rule=null);


internal static class DoctorSystem
{
    // Fixed scripts use JSON stdin as data. No downloaded script, interpolated
    // command line, shell path search or user-provided PowerShell is accepted.
    private const string ModuleIsolation = """
$PSModuleAutoLoadingPreference='None'
$ErrorActionPreference='Stop'
$env:PSModulePath=$PSHOME+'\Modules'
Microsoft.PowerShell.Core\Import-Module -Name ($PSHOME+'\Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1') -ErrorAction Stop
""";
    internal const string SecurityScript = """
Microsoft.PowerShell.Core\Import-Module -Name ($PSHOME+'\Modules\Microsoft.PowerShell.Diagnostics\Microsoft.PowerShell.Diagnostics.psd1') -ErrorAction Stop
Microsoft.PowerShell.Core\Import-Module -Name ($PSHOME+'\Modules\CimCmdlets\CimCmdlets.psd1') -ErrorAction Stop
$ErrorActionPreference='Stop'; $q=[Console]::In.ReadToEnd()|Microsoft.PowerShell.Utility\ConvertFrom-Json
$d=$false; $a=$false; $blocked=$false; $third=$false
try { $events=Microsoft.PowerShell.Diagnostics\Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-Windows Defender/Operational';Id=1116,1117,1121,1122,1123,1124;StartTime=(Microsoft.PowerShell.Utility\Get-Date).AddDays(-7)} -MaxEvents 256 -ErrorAction Stop; $d=$true
 foreach($e in $events){if($e.Id -notin 1122,1124 -and $e.ToXml().IndexOf($q.exePath,[StringComparison]::OrdinalIgnoreCase)-ge 0){$blocked=$true}}
} catch {if($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*'){$d=$true}}
try {$products=@(CimCmdlets\Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct -ErrorAction Stop);$a=$true;foreach($p in $products){if($p.displayName -notlike '*Defender*'){$third=$true}}}catch{}
@{defenderAvailable=$d;antivirusAvailable=$a;blocked=$blocked;thirdParty=$third}|Microsoft.PowerShell.Utility\ConvertTo-Json -Compress
""";
    internal const string FirewallScript = """
Microsoft.PowerShell.Core\Import-Module -Name ($PSHOME+'\Modules\CimCmdlets\CimCmdlets.psd1') -ErrorAction Stop
Microsoft.PowerShell.Core\Import-Module -Name ($PSHOME+'\Modules\NetSecurity\NetSecurity.psd1') -ErrorAction Stop
$ErrorActionPreference='Stop';$q=[Console]::In.ReadToEnd()|Microsoft.PowerShell.Utility\ConvertFrom-Json
$p=Microsoft.PowerShell.Utility\New-Object -ComObject HNetCfg.FwPolicy2
$gpo=@(NetSecurity\Get-NetFirewallRule -PolicyStore ActiveStore -ErrorAction Stop | Microsoft.PowerShell.Core\Where-Object {$_.PolicyStoreSourceType -eq 'GroupPolicy'})
$rows=@();foreach($r in $p.Rules){if($r.ApplicationName -ieq $q.exePath -or ($r.Enabled -and $r.Action -eq 0 -and [string]::IsNullOrEmpty($r.ApplicationName))){
 $source=if(@($gpo|Microsoft.PowerShell.Core\Where-Object {$_.DisplayName -eq $r.Name -or $_.Name -eq $r.Name}).Count -gt 0){'gpo'}else{'local'}
 function val($name){try {[string]$r.$name}catch{throw 'rule_property_unavailable'}}
 function setval($name){(($r.$name -split ','|Microsoft.PowerShell.Core\ForEach-Object {$_.Trim().ToLowerInvariant()}|Microsoft.PowerShell.Utility\Sort-Object -Unique)-join ',')}
 $rows+=@{name=[string]$r.Name;action=if($r.Action -eq 0){'block'}else{'allow'};direction=if($r.Direction -eq 1){'in'}else{'out'};enabled=[bool]$r.Enabled;
 protocol=[string]$r.Protocol;profiles=[string]$r.Profiles;localAddresses=(setval 'LocalAddresses');remoteAddresses=(setval 'RemoteAddresses');localPorts=(val 'LocalPorts');remotePorts=(val 'RemotePorts');interfaceTypes=(setval 'InterfaceTypes');interfaces=(@($r.Interfaces)|Microsoft.PowerShell.Utility\Sort-Object)-join ',';
 edgeTraversal=[bool]$r.EdgeTraversal;applicationName=[string]$r.ApplicationName;grouping=[string]$r.Grouping;description=[string]$r.Description;serviceName=[string]$r.ServiceName;icmpTypesAndCodes=(val 'IcmpTypesAndCodes');
 edgeTraversalOptions=(val 'EdgeTraversalOptions');localUserAuthorizedList=(val 'LocalUserAuthorizedList');remoteUserAuthorizedList=(val 'RemoteUserAuthorizedList');remoteMachineAuthorizedList=(val 'RemoteMachineAuthorizedList');localUserOwner=(val 'LocalUserOwner');secureFlags=(val 'SecureFlags');source=$source}
 if($rows.Count -gt 512){throw 'rule_count_limit'}
}}
@{policyBlocked=($p.LocalPolicyModifyState -ne 0);rules=@($rows)}|Microsoft.PowerShell.Utility\ConvertTo-Json -Compress -Depth 6
""";

    internal static readonly string FirewallMutation = FirewallScript.Replace("@{policyBlocked=($p.LocalPolicyModifyState -ne 0);rules=@($rows)}|Microsoft.PowerShell.Utility\\ConvertTo-Json -Compress -Depth 6", "") + """
$expected=$q.rule
if($q.operation -eq 'remove') {
 $found=@($rows|Microsoft.PowerShell.Core\Where-Object {$_.name -ceq $expected.name})
 if($found.Count -ne 1){throw 'rule_identity_changed'}
 foreach($property in $expected.PSObject.Properties){if([string]$found[0][$property.Name] -cne [string]$property.Value){throw 'rule_fingerprint_drift'}}
 $p.Rules.Remove($expected.name);'{}'
} elseif($q.operation -eq 'create') {
 if($p.LocalPolicyModifyState -ne 0 -or @($rows|Microsoft.PowerShell.Core\Where-Object {$_.source -eq 'gpo' -or ($_.enabled -and $_.action -eq 'block')}).Count -gt 0){throw 'blocking_policy'}
 if(@($p.Rules|Microsoft.PowerShell.Core\Where-Object {$_.Name -ceq $expected.name}).Count -gt 0){throw 'duplicate_rule_id'}
 $r=Microsoft.PowerShell.Utility\New-Object -ComObject HNetCfg.FwRule
 $r.Name=$expected.name;$r.ApplicationName=$expected.applicationName;$r.Grouping=$expected.grouping;$r.Description=$expected.description
 $r.Protocol=[int]$expected.protocol;$r.Direction=if($expected.direction -eq 'in'){1}else{2};$r.Action=1;$r.Enabled=$true
 $r.Profiles=[int]$expected.profiles;$r.LocalAddresses=$expected.localAddresses;$r.RemoteAddresses=$expected.remoteAddresses
 $r.LocalPorts=$expected.localPorts;$r.RemotePorts=$expected.remotePorts;$r.InterfaceTypes=$expected.interfaceTypes;$r.EdgeTraversal=$false
 $p.Rules.Add($r)
 # Re-read is returned by a separate fixed read script in the C# caller.
 $expected|Microsoft.PowerShell.Utility\ConvertTo-Json -Depth 6 -Compress
} else {throw 'unknown_action'}
""";
    internal static async Task<SecurityFacts> Security(string directory,CancellationToken token, ServerS5A3.ClientProfileSpec? spec = null) => JsonSerializer.Deserialize(
        await Run(SecurityScript,new(Path.Combine(directory,(spec ?? ServerS5A3.ClientProfileSpec.Resolve(null)).ExecutableName)),token),DoctorJson.Default.SecurityFacts)??throw new InvalidDataException();
    internal static async Task<DoctorFirewallState> Firewall(string directory,CancellationToken token, ServerS5A3.ClientProfileSpec? spec = null) => JsonSerializer.Deserialize(
        await Run(FirewallScript,new(Path.GetFullPath(Path.Combine(directory,(spec ?? ServerS5A3.ClientProfileSpec.Resolve(null)).ExecutableName))),token),DoctorJson.Default.DoctorFirewallState)??throw new InvalidDataException();
    internal static async Task<byte[]> Run(string script, DoctorSystemRequest request,CancellationToken token)
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell/v1.0/powershell.exe");
        var start=new ProcessStartInfo(path){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(path)!};
        start.Environment["PSModulePath"]=Path.Combine(Path.GetDirectoryName(path)!,"Modules");
        foreach(var arg in new[]{"-NoLogo","-NoProfile","-NonInteractive","-EncodedCommand",Convert.ToBase64String(Encoding.Unicode.GetBytes(ModuleIsolation+"\n[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);"+script))})start.ArgumentList.Add(arg);
        using var process=Process.Start(start)??throw new IOException();
        using var stop=token.Register(()=>{try{if(!process.HasExited)process.Kill(entireProcessTree:true);}catch(InvalidOperationException){} });
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request,DoctorJson.Default.DoctorSystemRequest)); process.StandardInput.Close();
        async Task<byte[]> Bounded(Stream source){using var result=new MemoryStream();var b=new byte[4096];int n;while((n=await source.ReadAsync(b,token))>0){if(result.Length+n>1024*1024)throw new InvalidDataException("probe_output_limit");result.Write(b,0,n);}return result.ToArray();}
        try {
            var output=Bounded(process.StandardOutput.BaseStream); var error=Bounded(process.StandardError.BaseStream);
            await Task.WhenAll(output,error,process.WaitForExitAsync(token));
            if(process.ExitCode!=0)throw new IOException("system_probe_unavailable");return await output;
        } finally {if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}}
    }
}
