#Requires -RunAsAdministrator
# 清理 Watt Toolkit / Steam++ 等加速器写入的 #S302 hosts 条目。
$hosts = 'C:\Windows\System32\drivers\etc\hosts'
$backup = "D:\hosts.backup-$(Get-Date -Format yyyyMMdd-HHmmss).txt"
Copy-Item $hosts $backup -Force
$lines = [IO.File]::ReadAllLines($hosts)
$kept = $lines | Where-Object { $_ -notmatch '#S302' }
[IO.File]::WriteAllLines($hosts, $kept, (New-Object Text.UTF8Encoding($false)))
ipconfig /flushdns | Out-Null
Write-Host "已清理 $($lines.Count - $kept.Count) 条加速器记录。备份：$backup"
Write-Host "请关闭并退出 Watt Toolkit / Steam++ 的加速功能，然后重新打开启动器登录。"
Resolve-DnsName 'api.minecraftservices.com' -Type A -ErrorAction SilentlyContinue |
    Select-Object Name, IPAddress
