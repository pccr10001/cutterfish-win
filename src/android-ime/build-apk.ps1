$ErrorActionPreference = "Stop"

$imeDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent (Split-Path -Parent $imeDir)
$outAssets = Join-Path $repoRoot "out\assets"
New-Item -ItemType Directory -Force -Path $outAssets | Out-Null
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA "Android\Sdk" }
$bt = Join-Path $sdk "build-tools\34.0.0"
$androidJar = Join-Path $sdk "platforms\android-34\android.jar"
$keystore = Join-Path $outAssets "cfwin-debug.jks"
$outApk = Join-Path $outAssets "HostImeBridge.apk"

if (-not (Test-Path $keystore)) {
    Write-Host "Generating local debug signing keystore at $keystore..."
    & keytool -genkeypair -v -keystore $keystore -storepass android -keypass android `
        -alias cfwin -keyalg RSA -keysize 2048 -validity 10000 `
        -dname "CN=CuttlefishWin, OU=Dev, O=Local, C=US"
    if ($LASTEXITCODE -ne 0) { throw "keytool failed to generate debug keystore" }
}

$buildDir = Join-Path $imeDir "build"
$resFlat = Join-Path $buildDir "res_flat"
$genDir = Join-Path $buildDir "gen"
$classesDir = Join-Path $buildDir "classes"
$dexDir = Join-Path $buildDir "dex"

foreach ($d in @($resFlat, $genDir, $classesDir, $dexDir)) {
    if (Test-Path $d) { Remove-Item -Recurse -Force $d }
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}

Write-Host "[1/5] Compiling resources with aapt2..."
& "$bt\aapt2.exe" compile --dir (Join-Path $imeDir "res") -o (Join-Path $buildDir "res.zip")
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

& "$bt\aapt2.exe" link `
    -I $androidJar `
    --manifest (Join-Path $imeDir "AndroidManifest.xml") `
    --java $genDir `
    -o (Join-Path $buildDir "unsigned.apk") `
    (Join-Path $buildDir "res.zip")
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }

Write-Host "[2/5] Compiling Java sources..."
$javaFiles = @(Get-ChildItem -Path (Join-Path $imeDir "src"), $genDir -Filter "*.java" -Recurse | ForEach-Object { $_.FullName })
& javac -source 11 -target 11 -encoding UTF-8 -classpath $androidJar -d $classesDir @javaFiles
if ($LASTEXITCODE -ne 0) { throw "javac failed" }

Write-Host "[3/5] Converting classes to DEX with d8..."
$classFiles = @(Get-ChildItem -Path $classesDir -Filter "*.class" -Recurse | ForEach-Object { $_.FullName })
& "$bt\d8.bat" --min-api 30 --lib $androidJar --output $dexDir @classFiles
if ($LASTEXITCODE -ne 0) { throw "d8 failed" }

Write-Host "[4/5] Packaging and zipaligning APK..."
$unsignedApk = Join-Path $buildDir "unsigned.apk"
$alignedApk = Join-Path $buildDir "aligned.apk"
if (Test-Path $alignedApk) { Remove-Item -Force $alignedApk }

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($unsignedApk, [System.IO.Compression.ZipArchiveMode]::Update)
try {
    $existing = $zip.GetEntry("classes.dex")
    if ($existing) { $existing.Delete() }
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $dexDir "classes.dex"), "classes.dex", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
} finally {
    $zip.Dispose()
}

& "$bt\zipalign.exe" -f -p 4 $unsignedApk $alignedApk
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }

Write-Host "[5/5] Signing HostImeBridge.apk..."
& "$bt\apksigner.bat" sign `
    --ks $keystore `
    --ks-key-alias cfwin `
    --ks-pass pass:android `
    --key-pass pass:android `
    --out $outApk `
    $alignedApk
if ($LASTEXITCODE -ne 0) { throw "apksigner failed" }

& "$bt\apksigner.bat" verify --print-certs $outApk | Out-String | Write-Host
Write-Host "BUILT OK: $outApk"
