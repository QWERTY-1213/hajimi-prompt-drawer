Set WshShell = CreateObject("WScript.Shell")
Set fso = CreateObject("Scripting.FileSystemObject")
baseDir = fso.GetParentFolderName(WScript.ScriptFullName)
exePath = baseDir & "\bin\PromptDrawer.exe"
If Not fso.FileExists(exePath) Then
    MsgBox "PromptDrawer.exe not found: " & exePath, 48, "PromptDrawer"
    WScript.Quit 1
End If
WshShell.CurrentDirectory = baseDir
WshShell.Run """" & exePath & """ --expanded", 1, False
