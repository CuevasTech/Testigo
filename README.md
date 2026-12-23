<p align="center">
  <img src="docs/images/banner-es.png" alt="Testigo: la CPU, la RAM, el disco y la red en la barra de tareas, y qué app los disparó mientras no mirabas" width="100%">
</p>

<p align="center">
  <b>Gratis, de código abierto, sin anuncios y sin conexión a Internet.</b>
  <br>
  <sub><a href="README.en.md">Read in English</a></sub>
</p>

<br>

<table align="center">
  <tr>
    <td><img src="docs/images/panel-mem-es.png" width="340" alt="Panel de Testigo con el gráfico de memoria de la última hora y el registro de picos"></td>
    <td valign="middle">
      <h3>Te dice qué app fue</h3>
      Si la CPU, la memoria o el disco pasan de su límite, se enciende un punto ámbar en la barra.<br><br>
      Si dura 10 segundos o más, queda apuntado: a qué hora, cuánto duró y qué app lo causó.
    </td>
  </tr>
  <tr>
    <td valign="middle">
      <h3>Un clic y ves el día entero</h3>
      El último minuto, la última hora o las últimas 24 horas de CPU, memoria, disco, red y GPU.<br><br>
      Tú eliges qué se ve en la barra, cómo y cada cuánto.
    </td>
    <td><img src="docs/images/panel-day-es.png" width="340" alt="Panel de Testigo con las últimas 24 horas de CPU y las apps que más usan"></td>
  </tr>
</table>

<br>

<h3 align="center">Casi no gasta</h3>

<p align="center">
  En reposo, entre un 0,01 y un 0,02 % de la CPU y unos 15 MB de memoria.<br>
  <sub>Medido en un Intel Core i7-9750H con Windows 11, actualizando cada segundo.</sub>
</p>

<br>

<details>
<summary>Compilar</summary>

Hace falta Windows 10 (2004) o posterior, el SDK de .NET 10 o posterior y Visual Studio con «Desarrollo para el escritorio con C++» (para el código nativo de Release).

```powershell
dotnet build src/Testigo.App -p:Platform=x64                               # depurar
dotnet publish src/Testigo.App -c Release -r win-x64 -p:Platform=x64       # versión nativa
```

Si el enlazador no encuentra `vswhere.exe`, añade al PATH `C:\Program Files (x86)\Microsoft Visual Studio\Installer`.

</details>

<p align="center">
  <sub>
    <a href="../../issues">Avisar de un fallo</a> ·
    <a href="docs/PRIVACY.md">Privacidad</a> ·
    <a href="LICENSE">Licencia GPL-3.0</a>
  </sub>
</p>
