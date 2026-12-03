# This fixed bootstrap runs in the Windows system PowerShell, not the user-writable
# update job. Only a verified copy of the running app is executed as administrator.
$ErrorActionPreference = 'Stop'
$created = $false
$keep = $false
try {
    $env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
    $json = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($data))
    $request = ConvertFrom-Json -InputObject $json
    $nonce = [guid]::ParseExact($request.Plan.Nonce, 'N').ToString('N')
    $root = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
    $job = [IO.Path]::Combine($root, "CodexQuota.Update-$nonce")
    if (($request.Plan.JobRoot -cne $job) -or [IO.Directory]::Exists($job) -or [IO.File]::Exists($job) -or
        ([IO.File]::GetAttributes($root) -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid protected updater location.' }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @('S-1-5-32-544', 'S-1-5-18', $request.UserSid)) {
        $identity = [Security.Principal.SecurityIdentifier]::new($sid)
        $rights = if ($sid -eq $request.UserSid) { 'ReadAndExecute' } else { 'FullControl' }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity, $rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    $null = [IO.Directory]::CreateDirectory($job, $acl)
    $created = $true
    $worker = [IO.Path]::Combine($job, 'Updater.exe')
    [IO.File]::Copy([IO.Path]::Combine($request.Plan.InstallRoot, 'CodexQuota.exe'), $worker, $false)
    $hasher = [Security.Cryptography.SHA256]::Create()
    $file = [IO.File]::OpenRead($worker)
    try { $hash = [BitConverter]::ToString($hasher.ComputeHash($file)).Replace('-', '') }
    finally { $file.Dispose(); $hasher.Dispose() }
    if ($hash -cne $request.WorkerHash) { throw 'The updater executable changed.' }
    $path = [IO.Path]::Combine($job, 'administrator-request.json')
    [IO.File]::WriteAllText($path, $json)
    $launch = [Diagnostics.ProcessStartInfo]::new($worker, ('--apply-update "' + $path + '"'))
    $launch.UseShellExecute = $false
    $launch.WorkingDirectory = $job
    foreach ($name in @($launch.EnvironmentVariables.Keys)) {
        if ($name -match '^(DOTNET_|COMPlus_|CORECLR_|COR_|DEVPATH$)') { $launch.EnvironmentVariables.Remove($name) }
    }
    $launch.EnvironmentVariables['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = [IO.Path]::Combine($job, 'runtime')
    $keep = $true
    $process = [Diagnostics.Process]::Start($launch)
    $process.WaitForExit()
    $keep = $process.ExitCode -ne 0
    exit $process.ExitCode
}
catch { exit 1 }
finally {
    if ($created -and -not $keep) {
        try { [IO.Directory]::Delete($job, $true) } catch { }
    }
}
