# Built-in Outlook connector. Drives classic Outlook for Windows through COM. It never sends mail.
$s = $env:CONNECTOR_SETTINGS | ConvertFrom-Json
try { $outlook = New-Object -ComObject Outlook.Application }
catch { throw 'Classic Outlook for Windows could not be started. The new Outlook and Outlook on the web are not supported.' }
$ns = $outlook.GetNamespace('MAPI')

function Get-MailInbox {
    if (-not $s.mailbox) { return $ns.GetDefaultFolder(6) }
    foreach ($store in $ns.Stores) {
        if ($store.DisplayName -eq $s.mailbox) { return $store.GetDefaultFolder(6) }
    }
    $who = $ns.CreateRecipient($s.mailbox)
    if (-not $who.Resolve()) { throw "The mailbox '$($s.mailbox)' was not found." }
    return $ns.GetSharedDefaultFolder($who, 6)
}

# "Inbox/Requests" starts at the inbox; any other path starts at the top of the mailbox.
function Get-MailFolder([string]$path) {
    $inbox = Get-MailInbox
    $parts = @($path -split '[\\/]' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($parts.Count -eq 0) { return $inbox }
    if ($parts[0] -in 'Inbox', '受信トレイ' -or $parts[0] -eq $inbox.Name) {
        $folder = $inbox
        $parts = @($parts | Select-Object -Skip 1)
    } else {
        $folder = $inbox.Parent
    }
    foreach ($part in $parts) {
        $next = $null
        foreach ($child in $folder.Folders) { if ($child.Name -eq $part) { $next = $child; break } }
        if (-not $next) { throw "The Outlook folder '$path' was not found ('$part')." }
        $folder = $next
    }
    return $folder
}

if ($env:CONNECTOR_KIND -eq 'input') {
    $folder = Get-MailFolder $s.folder
    $filters = @()
    if ($s.unreadOnly) { $filters += '"urn:schemas:httpmail:read" = 0' }
    if ([int]$s.days -gt 0) { $filters += "`"urn:schemas:httpmail:datereceived`" >= '$([datetime]::UtcNow.AddDays(-[int]$s.days).ToString('yyyy-MM-dd HH:mm', [cultureinfo]::InvariantCulture))'" }
    if ($s.subjectContains) { $filters += "`"urn:schemas:httpmail:subject`" like '%$($s.subjectContains.Replace("'", "''"))%'" }
    $items = $folder.Items
    if ($filters.Count -gt 0) { $items = $items.Restrict('@SQL=' + ($filters -join ' AND ')) }
    $items.Sort('[ReceivedTime]', $true)
    $max = [Math]::Min([int]$s.maxItems, [int]$env:CONNECTOR_MAX_RECORDS)
    $count = 0
    for ($m = $items.GetFirst(); $null -ne $m -and $count -lt $max; $m = $items.GetNext()) {
        if ($m.Class -ne 43) { continue }   # 43 = mail; meeting requests and reports are skipped
        $count++
        $from = $m.SenderEmailAddress
        if ($m.SenderEmailType -eq 'EX') {
            try { $from = $m.Sender.GetExchangeUser().PrimarySmtpAddress } catch { }
        }
        $body = [string]$m.Body
        if ($body.Length -gt 30000) { $body = $body.Substring(0, 30000) }
        [pscustomobject][ordered]@{
            source = $m.Subject
            subject = $m.Subject
            from = $from
            fromName = $m.SenderName
            to = $m.To
            cc = $m.CC
            receivedAt = $m.ReceivedTime.ToString('yyyy-MM-dd HH:mm:ss')
            body = $body
            attachments = (@($m.Attachments | ForEach-Object { $_.FileName }) -join ', ')
            unread = [bool]$m.UnRead
            _entryId = $m.EntryID
            _storeId = $folder.StoreID
        }
    }
    return
}

$target = if ($s.moveTo) { Get-MailFolder $s.moveTo } else { $null }
$done = 0
$failed = @()
foreach ($r in $Records) {
    try {
        $m = if ($r._storeId) { $ns.GetItemFromID($r._entryId, $r._storeId) } else { $ns.GetItemFromID($r._entryId) }
        if ($r.reply) {
            $draft = $m.Reply()
            $html = '<div>' + ([System.Net.WebUtility]::HtmlEncode($r.reply) -replace "`r?`n", '<br>') + '</div><br>'
            $old = [string]$draft.HTMLBody
            $at = [regex]::Match($old, '<body[^>]*>', 'IgnoreCase')
            $draft.HTMLBody = if ($at.Success) { $old.Insert($at.Index + $at.Length, $html) } else { $html + $old }
            $draft.Save()
        }
        if ($r.category) {
            $have = @(([string]$m.Categories) -split '[,;]' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
            if ($have -notcontains $r.category) { $m.Categories = (@($have) + $r.category) -join ', ' }
        }
        if ($s.markRead) { $m.UnRead = $false }
        if ($r.category -or $s.markRead) { $m.Save() }
        if ($target) { [void]$m.Move($target) }   # last: moving changes the item's id
        $done++
    } catch {
        $failed += "$($r.__source): $($_.Exception.Message)"
    }
}
Write-Output "Processed $done of $(@($Records).Count) mail(s)."
if ($failed.Count -gt 0) {
    $failed | ForEach-Object { Write-Output $_ }
    throw "Outlook: $($failed.Count) mail(s) failed, $done done. Running the step again repeats the ones that were done. First problem: $($failed[0])"
}
