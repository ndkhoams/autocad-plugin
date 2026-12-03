param(
	[Parameter(Mandatory = $true)]
	[string]$SourceFile,
	# Neu co OutputFile: ghi ban da dong dau vao do (thuong la obj\...\UpdateCommands.g.cs)
	# de build khong sua truc tiep file nguon dang duoc Git theo doi.
	[string]$OutputFile
)

$source = [System.IO.File]::ReadAllText($SourceFile)
$pattern = '(?m)(?<prefix>private const string BuildTimestamp = ")[0-9]{8}-[0-9]{6}(?<suffix>";)'
$matches = [System.Text.RegularExpressions.Regex]::Matches($source, $pattern)

if ($matches.Count -ne 1) {
	throw "Expected exactly one BuildTimestamp constant in '$SourceFile'."
}

$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$replacement = '${prefix}' + $timestamp + '${suffix}'
$updatedSource = [System.Text.RegularExpressions.Regex]::Replace($source, $pattern, $replacement)

$targetFile = $SourceFile
if (-not [string]::IsNullOrWhiteSpace($OutputFile)) {
	$targetFile = $OutputFile
	$targetDir = [System.IO.Path]::GetDirectoryName($targetFile)
	if (-not [string]::IsNullOrWhiteSpace($targetDir)) {
		[System.IO.Directory]::CreateDirectory($targetDir) | Out-Null
	}
}

if ($updatedSource -ne $source -or $targetFile -ne $SourceFile) {
	$encoding = New-Object System.Text.UTF8Encoding($false)
	[System.IO.File]::WriteAllText($targetFile, $updatedSource, $encoding)
}
