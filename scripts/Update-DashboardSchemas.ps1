#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$destination = Join-Path $PSScriptRoot '..\src\Kusto.Cli\DashboardSchemas'
$schemaRoot = 'https://dataexplorer.azure.com/static/d/schema'

# Keep only validation constraints and bundle relative references for offline evaluation.
function Convert-Schema($Node, [string]$File, [System.Collections.Generic.Queue[string]]$Pending) {
    if ($Node -is [bool]) { return $Node }

    $projection = [System.Management.Automation.OrderedHashtable]::new()
    foreach ($key in $Node.Keys) {
        $value = $Node[$key]
        switch -CaseSensitive ($key) {
            '$ref' {
                if ($value -cnotmatch '^(?<file>[a-zA-Z]+\.json)?(?:#(?<pointer>/.*)?)?$') {
                    throw "Unexpected reference '$value' in $File."
                }
                $target = if ($Matches.file) { $Matches.file } else { $File }
                $pointer = $Matches.pointer
                $Pending.Enqueue($target)
                $projection[$key] = if ($target -eq 'dashboard.json') { "#$pointer" } else { "#/`$defs/$target$pointer" }
            }
            { $_ -cin 'properties', '$defs' } {
                $map = [System.Management.Automation.OrderedHashtable]::new()
                foreach ($name in $value.Keys) {
                    $map[$name] = Convert-Schema $value[$name] $File $Pending
                }
                $projection[$key] = $map
            }
            { $_ -cin 'allOf', 'anyOf', 'oneOf' } {
                $projection[$key] = @(foreach ($child in $value) { Convert-Schema $child $File $Pending })
            }
            { $_ -cin 'additionalProperties', 'else', 'if', 'items', 'not', 'then' } {
                $projection[$key] = Convert-Schema $value $File $Pending
            }
            { $_ -cin 'const', 'enum', 'format', 'maximum', 'maxItems', 'maxLength', 'minimum', 'minItems', 'minLength', 'pattern', 'required', 'type', 'uniqueItems' } {
                $projection[$key] = $value
            }
            { $_ -cin '$comment', '$id', '$schema', 'default', 'description', 'errorMessage', 'examples', 'meta', 'number', 'string', 'stringArray', 'title' } { }
            'nullable' {
                if ($value -eq $true) {
                    $projection['nullable'] = $true
                }
            }
            default { throw "Unrecognized schema keyword '$key' in $File." }
        }
    }

    if ($projection.Contains('nullable')) {
        $projection.Remove('nullable')
        if (!$projection.Contains('type')) { throw "Unexpected nullable schema without type in $File." }
        $projection['type'] = @($projection['type']) + 'null'
    }

    return $projection
}

New-Item -ItemType Directory -Force $destination | Out-Null
foreach ($version in 20, 93) {
    $pending = [System.Collections.Generic.Queue[string]]::new()
    $seen = [System.Collections.Generic.HashSet[string]]::new()
    $pending.Enqueue('dashboard.json')
    while ($pending.Count) {
        $file = $pending.Dequeue()
        if (!$seen.Add($file)) { continue }
        $url = "$schemaRoot/$version/$file"
        $source = (Invoke-WebRequest $url).Content | ConvertFrom-Json -AsHashtable -Depth 100
        $schema = Convert-Schema $source $file $pending
        if ($file -eq 'dashboard.json') {
            $root = $schema
            $root['$schema'] = 'https://json-schema.org/draft/2020-12/schema'
            $root['$id'] = $url
        } else {
            $root['$defs'][$file] = $schema
        }
    }

    $json = ConvertTo-Json -InputObject $root -Depth 100 -Compress
    Set-Content -LiteralPath (Join-Path $destination "v$version.json") -Value $json -Encoding utf8NoBOM
}
