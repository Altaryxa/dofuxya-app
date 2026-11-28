@echo off
setlocal
cd /d "%~dp0"
rem Compile Dofuxya.exe (.NET 10, WPF) : un seul exe qui contient le moteur .NET, rien a installer pour le joueur.
rem Il faut le kit de compilation .NET 10 (SDK) : winget install Microsoft.DotNet.SDK.10
set "DOTNET=dotnet"
where dotnet >nul 2>nul || set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
"%DOTNET%" --list-sdks 2>nul | findstr /b "10." >nul
if errorlevel 1 (
  echo Kit de compilation .NET 10 introuvable : winget install Microsoft.DotNet.SDK.10
  if not defined CI pause
  exit /b 1
)
rem Numero de version et adresse des mises a jour, lus dans deux fichiers texte.
if not exist numero-version.txt (
  echo Fichier numero-version.txt introuvable.
  if not defined CI pause
  exit /b 1
)
set "VER="
set /p VER=<numero-version.txt
set "UPD="
if exist mise-a-jour.txt set /p UPD=<mise-a-jour.txt
for /f "tokens=* delims= " %%A in ("%VER%") do set "VER=%%A"
> src\AppVersion.cs echo [assembly: System.Reflection.AssemblyTitle("Dofuxya")] [assembly: System.Reflection.AssemblyProduct("Dofuxya")] [assembly: System.Reflection.AssemblyFileVersion("%VER%")] [assembly: System.Reflection.AssemblyVersion("%VER%")] [assembly: System.Runtime.Versioning.SupportedOSPlatform("windows10.0.17763.0")] namespace DofuxyaManager { internal static class AppVersion { public const string Number = "%VER%"; public const string UpdateBase = "%UPD%"; } }
echo Version %VER%

"%DOTNET%" publish Dofuxya.csproj -c Release -o obj\publication --nologo -v quiet
if errorlevel 1 (
  echo.
  echo La compilation a echoue.
  if not defined CI pause
  exit /b 1
)
copy /y obj\publication\Dofuxya.exe Dofuxya.exe >nul
if errorlevel 1 (
  echo.
  echo Dofuxya.exe est ouvert : ferme l'outil puis relance build.bat. Version compilee : obj\publication\Dofuxya.exe
  if not defined CI pause
  exit /b 1
)
echo OK : Dofuxya.exe est pret dans ce dossier.
if not defined CI pause
