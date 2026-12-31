function Invoke-WithDotNetPathOptOut {
    param([Parameter(Mandatory)][scriptblock] $Command)

    $previous = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH
    try {
        $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
        & $Command
    }
    finally {
        $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $previous
    }
}
