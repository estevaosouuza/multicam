# Build and run multicam-server Docker image (Windows PowerShell)

param(
    [string]$ImageName = "multicam-server:local",
    [int]$HttpPort = 8080,
    [int]$UdpPort = 54321
)

Write-Host "Building image $ImageName..."
docker build -t $ImageName .
if ($LASTEXITCODE -ne 0) { Write-Error "Docker build failed"; exit 1 }

Write-Host "Running container (HTTP:$HttpPort, UDP:$UdpPort)..."
# Note: Windows docker may handle UDP port mapping differently depending on backend
docker run --rm -p $HttpPort:8080 -p ${UdpPort}:${UdpPort}/udp --name multicam-server $ImageName
