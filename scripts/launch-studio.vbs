Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")
scriptDir = fso.GetParentFolderName(WScript.ScriptFullName)
rootDir = fso.GetParentFolderName(scriptDir)
dllPath = rootDir & "\src\PixelBar.App\bin\Debug\net10.0-windows10.0.19041.0\PixelBar.Studio.dll"
shell.CurrentDirectory = rootDir
shell.Run """dotnet"" exec """ & dllPath & """", 0, False
