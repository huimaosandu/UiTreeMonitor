$p = 'E:\ui-tree-monitor\publish.ps1'
$c = [IO.File]::ReadAllText($p, [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText($p, $c, [Text.UTF8Encoding]::new($true))
Write-Output 'BOM added: publish.ps1'
