# Política de privacidad / Privacy policy

*Última actualización / Last updated: 2026-12-23*

## Español

Testigo es una app gratuita y de código abierto que muestra en la barra de tareas cuánto se usan la CPU, la memoria, el disco, la red y la GPU de tu equipo, y apunta qué app causó los picos.

**No recoge, envía ni comparte ningún dato.** La app no se conecta a Internet, no tiene telemetría, no muestra publicidad y no usa servicios de terceros.

Para funcionar lee, en tu propio equipo, cuánto se usa cada recurso y el nombre y el consumo de los programas en marcha. No lee tus documentos, ni lo que haces dentro de cada programa, ni a qué webs te conectas.

Y guarda, **solo en tu equipo**, en la carpeta privada de la app (puedes abrirla desde *Ajustes > Registros técnicos*):

- `settings.json`: tus ajustes.
- `events.json`: el registro de picos: fecha y hora, duración, recurso y nombre de la app que lo causó. Se borra solo a los 7 días.
- `day.json`: el uso de cada recurso, minuto a minuto, de las últimas 24 horas. Sin nombres de apps.
- `logs\`: registros técnicos para resolver fallos de la propia app.

El registro puede dar una idea de qué programas se usan y cuándo a quien pueda entrar en tu cuenta de Windows. Puedes borrarlo cuando quieras en *Ajustes > Borrar el registro y el historial*.

Para borrarlo todo, desinstala la app: Windows elimina su carpeta.

Si tienes dudas, abre un aviso en https://github.com/CuevasTech/Testigo/issues

## English

Testigo is a free, open-source app that shows in the taskbar how much of your computer's CPU, memory, disk, network and GPU is in use, and logs which app was behind the spikes.

**It does not collect, send or share any data.** The app does not connect to the internet, has no telemetry, shows no ads and uses no third-party services.

To work it reads, on your own computer, how much of each resource is in use and the name and usage of the running programs. It does not read your documents, what you do inside each program or which websites you visit.

It stores, **only on your computer**, in the app's private folder (you can open it from *Settings > Technical logs*):

- `settings.json`: your settings.
- `events.json`: the log of spikes: date and time, duration, resource and the name of the app behind it. Deleted automatically after 7 days.
- `day.json`: how much of each resource was in use, minute by minute, over the last 24 hours. No app names.
- `logs\`: technical logs to troubleshoot problems with the app itself.

The log can give anyone with access to your Windows account an idea of which programs are used and when. You can clear it at any time in *Settings > Clear the log and history*.

To delete everything, uninstall the app: Windows removes its folder.

Questions: open an issue at https://github.com/CuevasTech/Testigo/issues
