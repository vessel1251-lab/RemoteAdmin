# Imports servers from an RDCMan .rdg file into RemoteAdmin.xml (next to RemoteAdmin.exe).
# Usage: powershell -ExecutionPolicy Bypass -File .\import-rdcman.ps1 -Rdg "C:\path\work.rdg"
param(
    [Parameter(Mandatory = $true)][string]$Rdg,
    [string]$Target = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Target) { $Target = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'RemoteAdmin.xml' }
if (Get-Process RemoteAdmin -ErrorAction SilentlyContinue) {
    throw 'RemoteAdmin is running. Close it first, otherwise it will overwrite the list when it exits.'
}
[xml]$src = [IO.File]::ReadAllText((Resolve-Path $Rdg))

# load existing list (merge) or start a new one
if (Test-Path $Target) { [xml]$dst = [IO.File]::ReadAllText($Target) }
else {
    [xml]$dst = '<?xml version="1.0"?><AppData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema"><Groups /><Servers /><QuickAdmin>true</QuickAdmin><WinX>-1</WinX><WinY>-1</WinY><WinW>1120</WinW><WinH>640</WinH><WinMax>false</WinMax><Splitter>220</Splitter></AppData>'
}
$groupsNode  = $dst.AppData.SelectSingleNode('Groups')
$serversNode = $dst.AppData.SelectSingleNode('Servers')
$existing = @{}
foreach ($s in $serversNode.SelectNodes('ServerEntry')) { $existing["$($s.Host)|$($s.Port)".ToLower()] = $true }

function Add-El($parent, $name, $value) {
    $e = $dst.CreateElement($name); $e.InnerText = [string]$value; [void]$parent.AppendChild($e)
}

$added = 0; $skipped = 0
function Walk($node, [string]$group) {
    foreach ($child in $node.ChildNodes) {
        if ($child.Name -eq 'group') {
            $g = $child.properties.name
            if (-not ($groupsNode.SelectNodes('string') | Where-Object { $_.InnerText -eq $g })) { Add-El $groupsNode 'string' $g }
            Walk $child $g
        }
        elseif ($child.Name -eq 'server') {
            $host_ = $child.properties.name
            $port = 3389
            if ($child.connectionSettings -and $child.connectionSettings.port) { $port = [int]$child.connectionSettings.port }
            $key = "$host_|$port".ToLower()
            if ($existing.ContainsKey($key)) { $script:skipped++; continue }
            $user = ''
            $lc = $child.logonCredentials
            if ($lc -and $lc.userName) { $user = if ($lc.domain) { "$($lc.domain)\$($lc.userName)" } else { $lc.userName } }
            $e = $dst.CreateElement('ServerEntry')
            Add-El $e 'Id' ([guid]::NewGuid().ToString('N'))
            Add-El $e 'Name' ($(if ($child.properties.displayName) { $child.properties.displayName } else { '' }))
            Add-El $e 'Host' $host_
            Add-El $e 'Port' $port
            Add-El $e 'User' $user
            Add-El $e 'Group' $group
            Add-El $e 'Admin' 'true'
            Add-El $e 'FullScreen' 'false'
            Add-El $e 'Width' 0
            Add-El $e 'Height' 0
            Add-El $e 'MultiMon' 'false'
            Add-El $e 'Public' 'false'
            Add-El $e 'Notes' ($(if ($child.properties.comment) { $child.properties.comment } else { '' }))
            Add-El $e 'LastConnected' '0001-01-01T00:00:00'
            [void]$serversNode.AppendChild($e)
            $existing[$key] = $true
            $script:added++
            "  + $host_ ($group)"
        }
    }
}

# the top-level <file> is the root group; its name becomes the group of servers placed directly in it
$file = $src.RDCMan.file
$rootGroup = $file.properties.name
if (-not ($groupsNode.SelectNodes('string') | Where-Object { $_.InnerText -eq $rootGroup })) { Add-El $groupsNode 'string' $rootGroup }
Walk $file $rootGroup

$dst.Save($Target)
"Added: $added, skipped (already present): $skipped -> $Target"
