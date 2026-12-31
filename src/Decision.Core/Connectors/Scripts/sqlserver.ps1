# Built-in SQL Server connector. Uses the SQL client that ships with Windows (.NET Framework).
if ($IsMacOS -or $IsLinux -or ($PSVersionTable.Platform -and $PSVersionTable.Platform -ne 'Win32NT')) {
    throw "The built-in SQL Server connector is Windows-only (it requires Windows PowerShell and .NET Framework System.Data.SqlClient). On macOS or Linux, use a custom script step instead."
}
$s = $env:CONNECTOR_SETTINGS | ConvertFrom-Json
$b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$b['Data Source'] = $s.server
$b['Initial Catalog'] = $s.database
$b['Application Name'] = 'Decision Studio'
$b['Connect Timeout'] = 15
# LocalDB is on this PC and does not support encryption.
$b['Encrypt'] = -not ($s.server -match '^\s*\(localdb\)')
$b['TrustServerCertificate'] = [bool]$s.trustServerCertificate
if ($s.user) {
    if (-not $s.password) { throw "The setting 'password' is needed when 'user' is set." }
    $b['User ID'] = $s.user
    $b['Password'] = $s.password
} else {
    $b['Integrated Security'] = $true
}

$con = New-Object System.Data.SqlClient.SqlConnection $b.ConnectionString
$tran = $null
$where = ''
try {
    $con.Open()
    $tran = $con.BeginTransaction()
    if ($env:CONNECTOR_KIND -eq 'input') {
        $max = [int]$env:CONNECTOR_MAX_RECORDS
        $cmd = $con.CreateCommand()
        $cmd.Transaction = $tran
        $cmd.CommandTimeout = 0
        $cmd.CommandText = $s.query
        $reader = $cmd.ExecuteReader()
        $names = @()
        for ($i = 0; $i -lt $reader.FieldCount; $i++) {
            $name = $reader.GetName($i)
            if (-not $name) { $name = "column$($i + 1)" }
            while ($names -contains $name) { $name = "${name}_$($i + 1)" }
            $names += $name
        }
        if ($names.Count -eq 0) { throw 'The query returned no result set. Use a SELECT.' }
        $count = 0
        while ($count -lt $max -and $reader.Read()) {
            $count++
            $row = [ordered]@{}
            for ($i = 0; $i -lt $names.Count; $i++) {
                $v = $reader.GetValue($i)
                if ($v -is [DBNull]) { $v = $null }
                elseif ($v -is [datetime]) {
                    $v = if ($v.TimeOfDay.Ticks -eq 0) { $v.ToString('yyyy-MM-dd') } else { $v.ToString('yyyy-MM-dd HH:mm:ss') }
                }
                elseif ($v -is [byte[]]) { $v = "(binary, $($v.Length) bytes)" }
                elseif (-not ($v -is [ValueType]) -or $v -is [guid] -or $v -is [timespan] -or $v -is [datetimeoffset]) { $v = "$v" }
                $row[$names[$i]] = $v
            }
            if ($names -notcontains 'source') { $row['source'] = "$($names[0]) $($row[$names[0]])" }
            [pscustomobject]$row
        }
        # Cancel first: closing a reader reads the rest of the rows.
        $cmd.Cancel()
        try { $reader.Close() } catch { }
    } else {
        $total = 0
        foreach ($r in $Records) {
            $where = " Record: $($r.__source)."
            $cmd = $con.CreateCommand()
            $cmd.Transaction = $tran
            $cmd.CommandTimeout = 0
            $cmd.CommandText = $s.statement
            foreach ($p in $r.PSObject.Properties) {
                if ($p.Name -eq '__source') { continue }
                $value = if ($null -eq $p.Value) { [DBNull]::Value } else { $p.Value }
                [void]$cmd.Parameters.AddWithValue("@$($p.Name)", $value)
            }
            $n = $cmd.ExecuteNonQuery()
            if ($n -eq 0) { Write-Output "No row matched: $($r.__source)" }
            if ($n -gt 0) { $total += $n }
        }
        $tran.Commit()
        $tran = $null
        Write-Output "Wrote $total row(s) for $(@($Records).Count) record(s) to $($s.database)."
    }
} catch {
    $e = $_.Exception
    while ($e.InnerException) { $e = $e.InnerException }
    $hint = if ($con.State -ne 'Open' -and $e.Message -match 'certificate|SSL|\u8a3c\u660e\u66f8') { " If this server uses its own certificate, turn on 'trustServerCertificate'." } else { '' }
    $undone = if ($env:CONNECTOR_KIND -eq 'input') { '' } else { ' Nothing was written.' }
    throw "SQL Server: $($e.Message)$where$undone$hint"
} finally {
    # An input never changes data: whatever the query did is rolled back.
    if ($tran) { try { $tran.Rollback() } catch { } }
    $con.Dispose()
}
