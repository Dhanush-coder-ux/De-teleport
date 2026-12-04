$ErrorActionPreference = "Stop"

Write-Host "Restoring RemoteX solution..."
dotnet restore RemoteX.sln

Write-Host "Building RemoteX solution..."
dotnet build RemoteX.sln --no-restore --configuration Release

Write-Host "Running RemoteX test suites..."
dotnet test RemoteX.sln --no-build --configuration Release --verbosity normal

Write-Host "Done."
