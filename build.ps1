# build.ps1 — сборка KinectVTuber.exe из всех src\**\*.cs.
# Компилятор: C# 5 (csc.exe из .NET Framework v4.0.30319), ВСЕГДА /platform:x64.
#
# Параметры:
#   -WithStubs  — подключить заглушки из stubs\ (только для проверки компиляции,
#                 пока нет реальных src\capture / src\engine; в финальный build не нужны)
#   -Clean      — очистить папку bin\ перед сборкой
#
# Заглушки из stubs\ в обычную сборку НЕ включаются. Если нет исходников capture/engine
# и не указан -WithStubs — скрипт падает с внятной ошибкой.
param(
    [switch]$WithStubs,
    [switch]$Clean,
    [switch]$NoDeploy
)

$ErrorActionPreference = 'Stop'

$root    = $PSScriptRoot
$srcDir  = Join-Path $root 'src'
$stubDir = Join-Path $root 'stubs'
$binDir  = Join-Path $root 'bin'
$outExe  = Join-Path $binDir 'KinectVTuber.exe'

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    Write-Host "ОШИБКА: компилятор не найден: $csc" -ForegroundColor Red
    exit 2
}

if (-not (Test-Path $srcDir)) {
    Write-Host "ОШИБКА: нет папки исходников: $srcDir" -ForegroundColor Red
    exit 2
}

# --- ссылки ---
$faceDll = 'C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409\bin\Microsoft.Kinect.Face.dll'
if (-not (Test-Path $faceDll)) {
    Write-Host "ОШИБКА: не найден Microsoft.Kinect.Face.dll: $faceDll" -ForegroundColor Red
    exit 2
}
$kinectGac = Get-ChildItem 'C:\Windows\Microsoft.NET\assembly\GAC_64\Microsoft.Kinect' -Recurse -Filter 'Microsoft.Kinect.dll' -ErrorAction SilentlyContinue | Select-Object -First 1
if ($kinectGac -eq $null) {
    Write-Host 'ОШИБКА: Microsoft.Kinect.dll не найден в GAC (GAC_64\Microsoft.Kinect\...)' -ForegroundColor Red
    exit 2
}

# --- исходники ---
$sources = @(Get-ChildItem -Path $srcDir -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName })
if ($sources.Count -eq 0) {
    Write-Host "ОШИБКА: нет исходников *.cs в $srcDir" -ForegroundColor Red
    exit 2
}

$captureSrc = @(Get-ChildItem -Path (Join-Path $srcDir 'capture') -Recurse -Filter '*.cs' -ErrorAction SilentlyContinue)
$engineSrc  = @(Get-ChildItem -Path (Join-Path $srcDir 'engine')  -Recurse -Filter '*.cs' -ErrorAction SilentlyContinue)

if ($captureSrc.Count -eq 0 -and $engineSrc.Count -eq 0 -and -not $WithStubs) {
    Write-Host 'ОШИБКА: нет исходников KinectVTuber.Capture / KinectVTuber.Engine (src\capture, src\engine).' -ForegroundColor Red
    Write-Host 'Дождись агентов capture/engine либо собери с ключом -WithStubs (заглушки из stubs\).' -ForegroundColor Yellow
    exit 3
}

# заглушки: подключаем только тех, чьи реальные исходники ещё отсутствуют
if ($WithStubs) {
    if ($captureSrc.Count -eq 0) {
        $capStub = Join-Path $stubDir 'Capture.Stub.cs'
        if (Test-Path $capStub) { $sources += $capStub; Write-Host 'stubs: добавлен Capture.Stub.cs (src\capture пуст)' }
        else { Write-Host 'ПРЕДУПРЕЖДЕНИЕ: src\capture пуст, но stubs\Capture.Stub.cs отсутствует' -ForegroundColor Yellow }
    } else {
        Write-Host 'stubs: Capture.Stub.cs пропущен (есть реальные src\capture\*.cs)'
    }
    if ($engineSrc.Count -eq 0) {
        $engStub = Join-Path $stubDir 'Engine.Stub.cs'
        if (Test-Path $engStub) { $sources += $engStub; Write-Host 'stubs: добавлен Engine.Stub.cs (src\engine пуст)' }
        else { Write-Host 'ПРЕДУПРЕЖДЕНИЕ: src\engine пуст, но stubs\Engine.Stub.cs отсутствует' -ForegroundColor Yellow }
    } else {
        Write-Host 'stubs: Engine.Stub.cs пропущен (есть реальные src\engine\*.cs)'
    }
}

# --- подготовка bin ---
if ($Clean -and (Test-Path $binDir)) { Remove-Item $binDir -Recurse -Force }
if (-not (Test-Path $binDir)) { New-Item -ItemType Directory -Path $binDir | Out-Null }

# --- команда компиляции ---
$refs = @(
    ('/r:' + $kinectGac.FullName),
    ('/r:' + $faceDll),
    '/r:System.dll',
    '/r:System.Web.Extensions.dll',
    '/r:System.Windows.Forms.dll',
    '/r:System.Drawing.dll'
)
$cscArgs = @('/nologo', '/platform:x64', ('/out:' + $outExe)) + $refs + $sources

Write-Host ''
Write-Host 'Команда сборки:'
Write-Host ('  ' + ($cscArgs -join ' ')) -ForegroundColor Cyan
Write-Host ''

& $csc @cscArgs
$code = $LASTEXITCODE

if ($code -ne 0) {
    Write-Host ''
    Write-Host ("СБОРКА ПРОВАЛЕНА (csc exit code: $code)") -ForegroundColor Red
    exit $code
}

# config.json рядом с exe: пользовательский bin-конфиг не перезатираем.
$cfgSrc = Join-Path $srcDir 'config.json'
$cfgBin = Join-Path $binDir 'config.json'
if (Test-Path $cfgSrc) {
    if (-not (Test-Path $cfgBin)) {
        Copy-Item $cfgSrc $cfgBin
        Write-Host 'config.json скопирован в bin\'
    } else {
        Write-Host 'config.json в bin\ оставлен пользовательским'
    }
}

if ($WithStubs) {
    Write-Host 'СТАБ-СБОРКА: деплой отключён, чтобы не заменить production exe' -ForegroundColor Yellow
    Write-Host ("СБОРКА ДЛЯ ПРОВЕРКИ КОМПИЛЯЦИИ: $outExe")
    exit 0
}
if ($NoDeploy) {
    Write-Host ("СБОРКА БЕЗ ДЕПЛОЯ: $outExe")
    exit 0
}

# --- деплой-шаг: целевая папка ВНЕ OneDrive ---
# Рантайм Kinect для приложений из облачных папок (OneDrive) даёт IsAvailable=False
# и пустой UniqueKinectId (проверено живьём 16.12.2026). Рядом с exe обязателен
# NuiDatabase\ — без него HighDefinitionFaceFrameSource..ctor падает с 0x80070002.
$deployDir = Join-Path $env:LOCALAPPDATA 'KinectVTuber'
try {
    if (-not (Test-Path $deployDir)) { New-Item -ItemType Directory -Path $deployDir | Out-Null }
    Copy-Item $outExe (Join-Path $deployDir 'KinectVTuber.exe') -Force
    # config.json в деплое НЕ перезатираем: юзер правит его ползунками GUI (--gui).
    $cfgDst = Join-Path $deployDir 'config.json'
    if ((Test-Path $cfgSrc) -and -not (Test-Path $cfgDst)) {
        Copy-Item $cfgSrc $cfgDst
        Write-Host 'config.json развёрнут (новый)'
    } elseif (Test-Path $cfgDst) {
        Write-Host 'config.json в деплое оставлен пользовательским (не перезатёрт)'
    }

    $sdkRoot = 'C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409'
    $faceRedist  = Join-Path $sdkRoot 'Redist\Face\x64'
    $fusionRedist = Join-Path $sdkRoot 'Redist\Fusion\x64'
    $dlls = @(
        (Join-Path $faceRedist 'Microsoft.Kinect.Face.dll'),
        (Join-Path $faceRedist 'Kinect20.Face.dll'),
        (Join-Path $fusionRedist 'Kinect20.Fusion.dll')
    )
    foreach ($dll in $dlls) {
        if (-not (Test-Path $dll)) {
            Write-Host ("ОШИБКА: обязательный dll не найден: " + $dll) -ForegroundColor Red
            exit 1
        }
        Copy-Item $dll (Join-Path $deployDir (Split-Path $dll -Leaf)) -Force
    }

    # Подкаталоги данных (зеркало robocopy /MIR):
    #   NuiDatabase — ОБЯЗАТЕЛЕН для HD Face (без него HighDefinitionFaceFrameSource..ctor
    #                 падает с 0x80070002); источник — Redist\Face\x64, fallback — SDK\bin;
    #   Database и vgbtechs — лежат в рабочей папке SDK bin наряду с NuiDatabase
    #   (оттуда работают официальные сэмплы); копируем их же, чтобы исключить
    #   любой неизвестный фактор в финальном e2e.
    $sdkBin = Join-Path $sdkRoot 'bin'
    $nuiSrc = Join-Path $faceRedist 'NuiDatabase'
    if (-not (Test-Path $nuiSrc)) { $nuiSrc = Join-Path $sdkBin 'NuiDatabase' }
    $dataDirs = @(
        @($nuiSrc, 'NuiDatabase', $true),
        @((Join-Path $sdkBin 'Database'), 'Database', $false),
        @((Join-Path $sdkBin 'vgbtechs'), 'vgbtechs', $false)
    )
    foreach ($p in $dataDirs) {
        $dataSrc = $p[0]; $dirName = $p[1]; $required = $p[2]
        if (-not (Test-Path $dataSrc)) {
            if ($required) {
                Write-Host ('ОШИБКА: ' + $dirName + ' не найден в SDK — HD Face трекинг не запустится (0x80070002)') -ForegroundColor Red
                exit 1
            } else {
                Write-Host ('ЗАМЕТКА: ' + $dirName + ' не найден в SDK — пропускаю') -ForegroundColor Yellow
            }
            continue
        }
        robocopy $dataSrc (Join-Path $deployDir $dirName) /MIR /NFL /NDL /NJH /NJS | Out-Null
        if ($LASTEXITCODE -ge 8) {
            Write-Host ('ОШИБКА: robocopy ' + $dirName + ' (код ' + $LASTEXITCODE + ')') -ForegroundColor Red
            exit 1
        }
    }

    Write-Host ''
    Write-Host ("ДЕПЛОЙ: " + $deployDir) -ForegroundColor Green
    Write-Host 'ЗАПУСКАТЬ ТОЛЬКО из этой папки — НЕ из OneDrive (IsAvailable=False + пустой UniqueKinectId)!' -ForegroundColor Yellow
} catch {
    Write-Host ('ОШИБКА: деплой не выполнен: ' + $_.Exception.Message) -ForegroundColor Red
    exit 1
}

$deployedExe = Join-Path $deployDir 'KinectVTuber.exe'
if (-not (Test-Path $deployedExe)) {
    Write-Host ('ОШИБКА: deployed exe отсутствует: ' + $deployedExe) -ForegroundColor Red
    exit 1
}
$srcHash = (Get-FileHash $outExe -Algorithm SHA256).Hash
$dstHash = (Get-FileHash $deployedExe -Algorithm SHA256).Hash
if ($srcHash -ne $dstHash) {
    Write-Host 'ОШИБКА: hash deployed exe не совпадает с собранным exe' -ForegroundColor Red
    exit 1
}

Write-Host ''
Write-Host ("СБОРКА И ДЕПЛОЙ УСПЕШНЫ: $deployedExe (исходников: $($sources.Count))") -ForegroundColor Green
exit 0