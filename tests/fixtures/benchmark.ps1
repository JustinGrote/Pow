function Get-BenchmarkItem {
    param([int] $Id)

    [pscustomobject] @{ Id = $Id; Name = "Item-$Id" }
}

function Get-BenchmarkSummary {
    param([int[]] $Id)

    foreach ($item in $Id) {
        Get-BenchmarkItem -Id $item
    }
}
