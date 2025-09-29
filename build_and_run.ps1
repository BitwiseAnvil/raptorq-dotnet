$ErrorActionPreference = 'Stop'

$commands = @(
    @{ Name = 'dotnet clean'; Script = { dotnet clean } },
    @{ Name = 'dotnet build -c Release'; Script = { dotnet build -c Release } },
    @{ Name = 'dotnet test -c Release'; Script = { dotnet test -c Release } },
    @{ Name = 'dotnet run --project RaptorQ.Runner -c Release'; Script = { dotnet run --project RaptorQ.Runner -c Release } },
    @{ Name = 'dotnet run --project RaptorQ.TestVectorVerifier -c Release'; Script = { dotnet run --project RaptorQ.TestVectorVerifier -c Release } },
    @{ Name = 'dotnet run --project RaptorQ.Example -c Release'; Script = { dotnet run --project RaptorQ.Example -c Release } }
)

foreach ($command in $commands) {
    Write-Host "==> Running $($command.Name)"
    & $command.Script
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Command '$($command.Name)' failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
}

Write-Host "All commands completed successfully."
exit 0
