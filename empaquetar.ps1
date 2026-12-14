# Prepara el paquete que OverInteractive instala: el servidor compilado y los datos que necesita.
#   .\empaquetar.ps1      deja paquete\path-of-exile-2-local.zip
# Uso personal: no distribuir. Lleva datos extraídos del juego; no lleva el juego, claves ni partidas.
$ErrorActionPreference = 'Stop'
$r = $PSScriptRoot; Set-Location $r
$salida = Join-Path $r 'paquete'; $armar = Join-Path $salida 'armar'
if (Test-Path $armar) { Remove-Item -Recurse -Force $armar }
New-Item -ItemType Directory -Force "$armar\server", "$armar\data\poe2" | Out-Null

foreach ($p in 'Gateway', 'Auth') {
    dotnet publish "src\GameServer.$p" -c Release -r win-x64 --self-contained -o "$armar\server" --artifacts-path "$salida\obra" --nologo -v q -p:DebugType=none
    if ($LASTEXITCODE) { throw "No compiló GameServer.$p" }
}
# Los datos: todo lo extraído menos el ejecutable del juego, las claves de este PC y las notas.
Get-ChildItem data\poe2 -File -Filter *.json | Where-Object Name -ne 'login-keys.json' | Copy-Item -Destination "$armar\data\poe2"
foreach ($d in 'schema', 'tables') { if (Test-Path "data\$d") { Copy-Item -Recurse "data\$d" "$armar\data\$d" } }
# El servidor lee los archivos del juego con un descompresor que corre en Node: van los dos, por si el PC no lo tiene.
if (-not (Test-Path Tools\ooz\node_modules\ooz-wasm)) { throw 'Falta Tools\ooz\node_modules: npm ci en Tools\ooz' }
New-Item -ItemType Directory -Force "$armar\Tools\node" | Out-Null
Copy-Item -Recurse Tools\ooz "$armar\Tools\ooz"
Copy-Item (Get-Command node -CommandType Application | Select-Object -First 1).Source "$armar\Tools\node\node.exe"
if (Test-Path config) { Copy-Item -Recurse config "$armar\config" }

$version = Get-Date -Format 'yyyy.MM.dd.HHmm'
[IO.File]::WriteAllText("$armar\version.txt", $version)
$zip = Join-Path $salida 'path-of-exile-2-local.zip'
if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($armar, $zip, 'Optimal', $false)
Remove-Item -Recurse -Force $armar
"{0} {1:n0} MB, versión {2}" -f $zip, ((Get-Item $zip).Length / 1MB), $version
