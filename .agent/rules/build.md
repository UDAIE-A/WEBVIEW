---
trigger: always_on
---

Whenever you make changes, confirm everything builds successfully by running the following command.

First, get your solution name.  
In this example, the solution file is **WEBVIEW.sln**.

```powershell
& "C:\Program Files (x86)\MSBuild\14.0\Bin\MSBuild.exe" WEBVIEW.sln /p:Configuration=Release
```
