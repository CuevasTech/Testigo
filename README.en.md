<p align="center">
  <img src="docs/images/banner-en.png" alt="Testigo: CPU, RAM, disk and network in the taskbar, and which app was behind the spike while you were away" width="100%">
</p>

<p align="center">
  <b>Free, open source, no ads and no internet connection.</b>
  <br>
  <sub><a href="README.md">Leer en español</a></sub>
</p>

<br>

<table align="center">
  <tr>
    <td><img src="docs/images/panel-mem-en.png" width="340" alt="Testigo panel with the last hour of memory and the log of spikes"></td>
    <td valign="middle">
      <h3>It tells you which app it was</h3>
      When CPU, memory or disk goes over its limit, an amber dot lights up in the bar.<br><br>
      If it lasts 10 seconds or more, it is logged: when, for how long and which app was behind it.
    </td>
  </tr>
  <tr>
    <td valign="middle">
      <h3>One click shows the whole day</h3>
      The last minute, the last hour or the last 24 hours of CPU, memory, disk, network and GPU.<br><br>
      You choose what the bar shows, how it looks and how often it updates.
    </td>
    <td><img src="docs/images/panel-day-en.png" width="340" alt="Testigo panel with the last 24 hours of CPU and the apps using it most"></td>
  </tr>
</table>

<br>

<h3 align="center">It uses next to nothing</h3>

<p align="center">
  When idle, 0.01–0.02% of the CPU and about 15 MB of memory.<br>
  <sub>Measured on an Intel Core i7-9750H with Windows 11, updating every second.</sub>
</p>

<br>

<details>
<summary>Build</summary>

You need Windows 10 (2004) or later, the .NET 10 SDK or later, and Visual Studio with “Desktop development with C++” (for the native Release build).

```powershell
dotnet build src/Testigo.App -p:Platform=x64                               # debug
dotnet publish src/Testigo.App -c Release -r win-x64 -p:Platform=x64       # native build
```

If the linker cannot find `vswhere.exe`, add `C:\Program Files (x86)\Microsoft Visual Studio\Installer` to the PATH.

</details>

<p align="center">
  <sub>
    <a href="../../issues">Report a bug</a> ·
    <a href="docs/PRIVACY.md">Privacy</a> ·
    <a href="LICENSE">GPL-3.0 license</a>
  </sub>
</p>
