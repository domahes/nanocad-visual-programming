param([switch] $UnsupportedVersion)

$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

# A separate MCP implementation that uses only PowerShell and JSON-RPC messages.
while ($null -ne ($line = [Console]::ReadLine())) {
    $message = ConvertFrom-Json -InputObject $line -AsHashtable
    if (-not $message.Contains('id')) {
        continue
    }

    $response = [ordered]@{ jsonrpc = '2.0'; id = $message.id }
    switch ($message.method) {
        'initialize' {
            $negotiated = if ($UnsupportedVersion) { '1900-01-01' } else { '2024-11-05' }
            $response.result = @{
                protocolVersion = $negotiated
                capabilities = @{ tools = @{} }
                serverInfo = @{ name = 'release-stdio-fixture'; version = '1.0' }
            }
        }
        'tools/list' {
            $response.result = @{
                tools = @(@{
                    name = 'measure'
                    description = 'Return the requested span.'
                    inputSchema = @{ type = 'object' }
                })
            }
        }
        'tools/call' {
            if ($message.params.name -ne 'measure') {
                $response.error = @{ code = -32602; message = 'Unknown tool.' }
                break
            }

            $arguments = $message.params.arguments
            if ($arguments.mode -eq 'delay') {
                $delay = if ($arguments.delayMs -is [long]) { [int] $arguments.delayMs } else { 800 }
                Start-Sleep -Milliseconds $delay
            }
            $span = if ($arguments.mode -eq 'wrong-type') { 'incorrect' } else { $arguments.span }
            $encoded = ConvertTo-Json -Compress -InputObject @{ span = $span }
            # The older peer sends JSON in text content without structuredContent.
            $response.result = @{
                isError = $false
                content = @(@{ type = 'text'; text = $encoded })
            }
        }
        default {
            $response.error = @{ code = -32601; message = 'Method not found.' }
        }
    }
    [Console]::WriteLine((ConvertTo-Json -InputObject $response -Compress -Depth 12))
}
