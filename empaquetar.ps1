# Prepara el paquete que OverInteractive instala: servidor, herramientas y generador de datos.
#   .\empaquetar.ps1 [-Python <carpeta>]      deja paquete\path-of-exile-2-local.zip y su .version.json
# Para publicarlo se suben los dos a loaders/ en R2: primero el zip.
# No lleva nada del juego: los datos se sacan en cada PC del Path of Exile 2 instalado (scripts\re\poe2\install_data.py).
# Lleva todo lo necesario para hacerlo (.NET, Node y Python incluidos): el usuario no instala nada.
param([string]$Python = "$env:LOCALAPPDATA\Programs\Python\Python312")
$ErrorActionPreference = 'Stop'
$r = $PSScriptRoot; Set-Location $r
$salida = Join-Path $r 'paquete'; $armar = Join-Path $salida 'armar'
if (Test-Path $armar) { Remove-Item -Recurse -Force $armar }
New-Item -ItemType Directory -Force "$armar\server", "$armar\data", "$armar\Tools\node", "$armar\Tools\python", "$armar\scripts\re\poe2", "$armar\licenses" | Out-Null

foreach ($p in 'src\GameServer.Gateway', 'src\GameServer.Auth', 'scripts\re\poe2\steamdump\SteamDump.csproj', 'scripts\re\levelgen\LevelGen.csproj') {
    dotnet publish $p -c Release -r win-x64 --self-contained -o "$armar\server" --artifacts-path "$salida\obra" --nologo -v q -p:DebugType=none -p:PublishReadyToRun=true
    if ($LASTEXITCODE) { throw "No compiló $p" }
}
Copy-Item -Recurse data\schema "$armar\data\schema"
if (Test-Path config) { Copy-Item -Recurse config "$armar\config" }

# El generador de datos, y los monstruos que nombran los guiones de los jefes (aquí están las fuentes; allí no).
Copy-Item scripts\re\ot_components.py "$armar\scripts\re"
Copy-Item scripts\re\poe2\*.py, scripts\re\poe2\buff-lists.json "$armar\scripts\re\poe2"
$jefes = Get-ChildItem src\GameServer.Core\Protocol\Instance\Bosses\*.cs | Select-String '"(Metadata/Monsters/[^"]+)"' -AllMatches |
    ForEach-Object { $_.Matches } | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
[IO.File]::WriteAllText("$armar\scripts\re\poe2\boss-script-monsters.json", (ConvertTo-Json @($jefes)))

# Los archivos del juego se descomprimen con ooz-wasm, que corre en Node.
if (-not (Test-Path Tools\ooz\node_modules\ooz-wasm)) { throw 'Falta Tools\ooz\node_modules: npm ci en Tools\ooz' }
Copy-Item -Recurse Tools\ooz "$armar\Tools\ooz"
$node = (Get-Command node -CommandType Application | Select-Object -First 1).Source
Copy-Item $node "$armar\Tools\node\node.exe"
# Python, sin lo que no usa (pruebas, ventanas, instalador de paquetes).
if (-not (Test-Path "$Python\python312.dll")) { throw "No encuentro Python 3.12 en $Python" }
Copy-Item "$Python\python.exe", "$Python\python3.dll", "$Python\python312.dll", "$Python\vcruntime140.dll", "$Python\vcruntime140_1.dll" "$armar\Tools\python"
robocopy "$Python\Lib" "$armar\Tools\python\Lib" /E /NFL /NDL /NJH /NJS /NP /XD __pycache__ test tests idlelib tkinter ensurepip site-packages lib2to3 turtledemo venv pydoc_data unittest | Out-Null
robocopy "$Python\DLLs" "$armar\Tools\python\DLLs" /E /NFL /NDL /NJH /NJS /NP /XF _test*.pyd _tkinter.pyd tcl86t.dll tk86t.dll | Out-Null

# Licencias: la nuestra y las de lo que va dentro.
Copy-Item LICENSE, THIRD-PARTY-NOTICES.md "$armar"
Copy-Item "$Python\LICENSE.txt" "$armar\licenses\python-LICENSE.txt"
Copy-Item Tools\ooz\node_modules\ooz-wasm\LICENSE "$armar\licenses\ooz-wasm-LICENSE.txt"
Copy-Item data\schema\LICENSE "$armar\licenses\dat-schema-LICENSE.txt"
$carpetas = @(Split-Path $node) + @((Get-Item (Split-Path $node)).Target)
$licencia = $carpetas | Where-Object { $_ } | ForEach-Object { Join-Path $_ 'LICENSE' } | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $licencia) { throw "Falta la licencia de Node junto a $node" }
Copy-Item $licencia "$armar\licenses\node-LICENSE.txt"
[IO.File]::WriteAllText("$armar\SOURCE.txt", "Source code of this version (GPL-2.0): https://github.com/overabstractor/LocalExile2/tree/$(git rev-parse HEAD)`r`n")

# La versión de los datos solo cambia si cambia el generador: una mejora del servidor no obliga a generarlos otra vez.
$huella = Get-ChildItem "$armar\scripts", "$armar\data\schema" -Recurse -File | Sort-Object FullName | Get-FileHash -Algorithm SHA256 | ForEach-Object Hash
$sha = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::ASCII.GetBytes($huella -join ''))
[IO.File]::WriteAllText("$armar\data-version.txt", ([BitConverter]::ToString($sha) -replace '-', '').Substring(0, 16))
# Tres números, que es lo que compara la app: año, mes, y día con hora (13 a las 23:09 = 132309).
$version = Get-Date -Format 'yyyy.M.dHHmm'
[IO.File]::WriteAllText("$armar\version.txt", $version)

# Nada del juego, ni claves, ni partidas.
$mal = Get-ChildItem $armar -Recurse -File | Where-Object {
    $_.Name -match '^(PathOfExile.*|login-keys\.json|saves\.db.*|instance-secret\.bin|poe2db-mods\.json)$|\.(datc64|bundle\.bin|dds)$' -or $_.FullName -like "*\data\poe2\*" }
if ($mal) { throw "Sobra en el paquete: $($mal.Name -join ', ')" }
$zip = Join-Path $salida 'path-of-exile-2-local.zip'
if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($armar, $zip, 'Optimal', $false)
Remove-Item -Recurse -Force $armar
[IO.File]::WriteAllText("$salida\path-of-exile-2-local.version.json", (ConvertTo-Json -Compress @{ version = $version; sha256 = (Get-FileHash $zip -Algorithm SHA256).Hash }))
"{0} {1:n0} MB, versión {2}" -f $zip, ((Get-Item $zip).Length / 1MB), $version
