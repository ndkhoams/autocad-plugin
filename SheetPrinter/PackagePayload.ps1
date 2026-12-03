[CmdletBinding()]
param(
	[Parameter(Mandatory = $true)]
	[string]$PayloadZip,

	[Parameter(Mandatory = $true)]
	[string]$R23Output,

	[Parameter(Mandatory = $true)]
	[string]$R24Output,

	[Parameter(Mandatory = $true)]
	[string]$R25Output,

	# Neu co OutputZip: ghi payload da lam moi vao do (thuong la obj\...\payload.zip),
	# giu nguyen file seed PayloadZip (tracked) khong bi build sua -> working tree sach.
	[string]$OutputZip
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $PayloadZip -PathType Leaf)) {
	throw "Payload ZIP not found: $PayloadZip"
}

$outputs = @{
	R23 = $R23Output
	R24 = $R24Output
	R25 = $R25Output
}

foreach ($output in $outputs.GetEnumerator()) {
	if (-not (Test-Path -LiteralPath $output.Value -PathType Container)) {
		throw "$($output.Key) build output not found: $($output.Value)"
	}
}

$destinationZip = $PayloadZip
if (-not [string]::IsNullOrWhiteSpace($OutputZip)) {
	$destinationZip = $OutputZip
	$destinationDir = [System.IO.Path]::GetDirectoryName($destinationZip)
	if (-not [string]::IsNullOrWhiteSpace($destinationDir)) {
		New-Item -ItemType Directory -Path $destinationDir -Force | Out-Null
	}
}

$workDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ("CADtoolsPayload_" + [Guid]::NewGuid().ToString('N'))
$stagingDirectory = Join-Path $workDirectory 'staging'
$tempZip = Join-Path ([System.IO.Path]::GetDirectoryName($destinationZip)) ("payload." + [Guid]::NewGuid().ToString('N') + '.zip')

try {
	New-Item -ItemType Directory -Path $stagingDirectory -Force | Out-Null
	Expand-Archive -LiteralPath $PayloadZip -DestinationPath $stagingDirectory -Force

	$bundleDirectory = Join-Path $stagingDirectory 'CADtools.bundle'
	if (-not (Test-Path -LiteralPath $bundleDirectory -PathType Container)) {
		throw "CADtools.bundle was not found in payload: $PayloadZip"
	}

	foreach ($group in $outputs.Keys) {
		$destination = Join-Path $bundleDirectory "Contents$group"
		if (Test-Path -LiteralPath $destination) {
			Remove-Item -LiteralPath $destination -Recurse -Force
		}

		New-Item -ItemType Directory -Path $destination -Force | Out-Null
		Copy-Item -Path (Join-Path $outputs[$group] '*') -Destination $destination -Recurse -Force
	}

	Compress-Archive -Path (Join-Path $stagingDirectory '*') -DestinationPath $tempZip -CompressionLevel Optimal
	Move-Item -LiteralPath $tempZip -Destination $destinationZip -Force
}
finally {
	if (Test-Path -LiteralPath $tempZip) {
		Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
	}

	if (Test-Path -LiteralPath $workDirectory) {
		Remove-Item -LiteralPath $workDirectory -Recurse -Force -ErrorAction SilentlyContinue
	}
}

Write-Host "Updated payload: $destinationZip"
