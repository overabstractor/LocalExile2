# Abre Path of Exile 2 (copia local, 1.0.0) contra los servidores de este PC. Uso personal: no distribuir.
#   .\jugar.ps1          arranca los servidores y el juego
#   .\jugar.ps1 -Parar   cierra el juego local y los servidores
#   -Dano 25             % del daño normal de los monstruos (100 = como el juego)
#   -NivelMonstruos 10   nivel de los monstruos de los viewers (por defecto, el del jugador)
#   -Maximo 12           monstruos de viewers vivos a la vez (los demás esperan su turno)
#   -Botin 45            segundos que sigue en el suelo lo que no se recoge (0 = siempre); el oro, los orbes, las gemas y las runas se recogen solos
#   -Area 9875           dónde empieza la partida: 9875 Clearfell, 3f70 el pueblo
param([switch]$Parar, [int]$NivelMonstruos = 0, [int]$Dano = 25, [int]$Maximo = 12, [int]$Botin = 45, [string]$Area = '9875',
    [string]$Copia = $env:LOCALEXILE2_COPIA, [string]$Juego = $env:LOCALEXILE2_JUEGO)
# Abierto desde la app no hay consola: los fallos se enseñan en una ventana.
trap { [void](New-Object -ComObject WScript.Shell).Popup($_.Exception.Message, 30, 'Path of Exile 2 local', 48); exit 1 }
if (-not $Copia -or -not $Juego) { throw 'Indica -Copia (la copia preparada del juego) y -Juego (la carpeta de Steam), o LOCALEXILE2_COPIA y LOCALEXILE2_JUEGO.' }
$r = $PSScriptRoot; $dir = $Copia; Set-Location $r
Get-Process PathOfExileSteam_le2, GameServer.Auth, GameServer.Gateway -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -like "$r\*" -or $_.Path -like "$dir\*" } | Stop-Process -Force
if ($Parar) { 'Juego local y servidores cerrados.'; return }
Start-Sleep 2

# Seguridad: el cliente modificado solo puede llamar a este PC.
$lista = [Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes("$dir\gateway_list.txt"))
if ($lista -match 'pathofexile2\.com') { throw 'gateway_list.txt apunta a los servidores de GGG: no abro el cliente modificado.' }
if (-not (Get-Process steam -ErrorAction SilentlyContinue)) { throw 'Abre Steam e inicia sesión primero: el juego lo necesita para arrancar.' }

# El emulador no atiende «clic para mover»: en Options > Input, «Input Method» debe ser WASD (ya quedó guardado así).

$juego = Join-Path $Juego 'Bundles2'   # solo lectura
$env:Game_CLIENT = 'poe2'; $env:Game_POE2_BUILD = '1.0'; $env:Game_LOGIN_PORT = '21265'
$env:Game_POE2_BUNDLES = $juego; $env:POE2_BUNDLES = $juego; $env:LEVELGEN_POE2_BUNDLES = $juego
$env:Game_POE2_VIEWERS = '1'; $env:Game_POE2_BOSSES = '1'; $env:Game_POE2_MONSTER_DAMAGE = "$Dano"; $env:Game_POE2_VIEWER_MAX = "$Maximo"; $env:Game_POE2_GROUND_SECONDS = "$Botin"
$env:Game_POE2_VIEWER_LEVEL = $(if ($NivelMonstruos -gt 0) { "$NivelMonstruos" }); $env:Game_POE2_START_AREA = $(if ($Area) { $Area })
New-Item -ItemType Directory -Force logs | Out-Null
$bin = 'bin\Release\net10.0'
Start-Process "src\GameServer.Gateway\$bin\GameServer.Gateway.exe" -WindowStyle Hidden -RedirectStandardOutput logs\gateway.log -RedirectStandardError logs\gateway.err
Start-Process "src\GameServer.Auth\$bin\GameServer.Auth.exe" -ArgumentList 'serve', 'data\poe2\login-keys.json' -WindowStyle Hidden -RedirectStandardOutput logs\auth.log -RedirectStandardError logs\auth.err
Start-Sleep 4
$n = @(Get-NetTCPConnection -State Listen -LocalAddress 127.0.0.1 -ErrorAction SilentlyContinue | Where-Object LocalPort -in 6112, 21265, 20495, 58407).Count
if ($n -lt 4) { Get-Content logs\*.err; throw "Solo arrancaron $n de 4 servicios locales." }
$env:SteamAppId = '2694490'; $env:SteamGameId = '2694490'
Start-Process "$dir\PathOfExileSteam_le2.exe" -ArgumentList '--nopatch' -WorkingDirectory $dir
'Servidores listos. El juego tarda un par de minutos en llegar a «Log In»; después, Play.'
