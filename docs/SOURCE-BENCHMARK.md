# Medir lecturas independientes sin copiar

Base: motor de lectores independientes integrado en `main` por PR #17; activado por defecto cuando el origen y los destinos son elegibles (ver README). Este banco solo lee el archivo indicado y crea el informe JSON mediante `CreateNew`; nunca sobrescribe un informe anterior ni escribe en destinos.

```powershell
./RepartoCopier.WinUI.exe --source-bench 'H:\ISOS\archivo.iso' 'C:\Temp\source-bench.json' --readers 1,2,4 --seconds 20
```

Cada lector abre el mismo archivo con la ruta Direct I/O del motor cuando el volumen permite la alineación; si no, usa el mismo modo buffered secuencial. Lee bloques de 8 MiB, hashea con BLAKE3 en serie con su lectura y repite el archivo completo hasta cubrir el tiempo solicitado. No interviene un escritor ni VERIFY. El último pase puede prolongar el tiempo real más allá de `--seconds`. El resultado indica bytes Direct por lector para distinguir la ruta efectivamente usada, tiempos de lectura y hash, velocidad por lector y agregada, CPU del proceso normalizada entre todos los procesadores lógicos y SHA de compilación. No se infiere de ahí el rendimiento de COPY.

## Referencia física de COPY

El [PR #19](https://github.com/ReinierTutoriales/disk-duplicator/pull/19) registra cinco ISO de 28,24 GiB en total. De HDD USB a tres NVMe, la lectura por turnos tardó 14:02 (unos 35 MB/s por destino). Con lectura compartida y anticipada tardó 4:26 (112 MB/s por destino y el HDD leyendo el 99,97 % del tiempo). Con origen NVMe y destinos mixtos, los NVMe terminaron en unos 30 s mientras el USB seguía copiando.

Para detectar regresiones en esas rutas, comprobar una sola lectura y un solo cálculo BLAKE3 en el primer caso y la finalización de cada destino rápido mientras el lento sigue ocupado en el segundo. Los tiempos corresponden al equipo de aquella prueba. Comparar tiempos solo en condiciones equivalentes.

## Mediciones físicas del 14 de diciembre de 2026

Cuatro diagnósticos del propietario, RepartoCopier 2.3.0, [revisión 0e1f513](https://github.com/ReinierTutoriales/disk-duplicator/commit/0e1f5132b3b81e4dc6438cc983e37bddc8a900bd), esquema 5. Una ejecución por combinación, lectores independientes y verificación final desactivada. Cada destino recibió 152 archivos (6 109 727 328 bytes). En total, 1 672 copias de archivo y 67 207 000 608 bytes escritos. Todos terminaron sin omisiones, errores ni reintentos. Las letras identifican los destinos de estas pruebas. El informe no identifica el disco de origen.

| Inicio UTC−5 | Destinos | COPY (s) | Bytes leídos | Bytes reutilizados | Pico conjunto (MiB) |
|---|---|---:|---:|---:|---:|
| 16:18:11 | C/F | 4.255 | 11847711515 | 371743141 | 220.64 |
| 16:19:59 | D/E | 23.730 | 12219454656 | 0 | 256.00 |
| 16:22:29 | H/I | 145.230 | 12219454656 | 0 | 256.00 |
| 16:27:11 | D/E/F/H/I | 145.177 | 30548632765 | 3875 | 240.27 |

| Grupo | Disco | Bus / medio informado | Copia (s) | Fin desde inicio del seguimiento (s) | MB/s |
|---|---|---|---:|---:|---:|
| C/F | C | NVMe / SolidState | 4.170 | 5.368 | 1465.10 |
| C/F | F | NVMe / SolidState | 4.179 | 5.378 | 1461.90 |
| D/E | D | SATA / SolidState | 23.652 | 23.730 | 258.32 |
| D/E | E | NVMe / SolidState | 3.738 | 3.817 | 1634.28 |
| H/I | H | USB / SolidState | 145.139 | 145.230 | 42.10 |
| H/I | I | USB / Unknown | 58.632 | 58.723 | 104.20 |
| D/E/F/H/I | D | SATA / SolidState | 20.878 | 20.980 | 292.64 |
| D/E/F/H/I | E | NVMe / SolidState | 3.228 | 3.329 | 1892.83 |
| D/E/F/H/I | F | NVMe / SolidState | 2.965 | 3.066 | 2060.65 |
| D/E/F/H/I | H | USB / SolidState | 145.075 | 145.176 | 42.11 |
| D/E/F/H/I | I | USB / Unknown | 58.871 | 58.972 | 103.78 |

Velocidad = `Written / CopyDuration.TotalSeconds / 1 000 000`. El fin corresponde a `CopyFinishedAt`. El propietario identifica H e I como HDD USB 3.0. La tabla conserva el medio informado por Windows. Las cifras de tiempo de escritura incluyen esperas de E/S y no cuantifican la saturación física.

En el grupo de cinco, F y E terminaron antes de 3,34 s de seguimiento e I antes de 59 s, mientras H tardó 145,18 s. F tuvo compañeros distintos en ambas pruebas. Estas ejecuciones por parejas y en grupo no establecen velocidades individuales máximas ni una mejora causal.

La revisión medida solo agrupaba lecturas simultáneas. En C/F reutilizó 371 743 141 bytes (3,04 % de los bytes procesados por BLAKE3). En el grupo de cinco solo reutilizó 3 875 bytes. D/E y H/I no tenían dos destinos NVMe. Para evaluar la reutilización posterior, repetir cada grupo con el mismo origen, datos y destinos vacíos al menos tres veces, alternando revisiones. Comparar medianas y dispersión de duración por disco, lecturas, CPU, pico de memoria y errores. En la nueva revisión, `ResidentSourceBytes` es un subconjunto de `CoalescedSourceBytes`. Su ausencia en esta referencia es esperada. Comprobar la integridad por separado con VERIFY y conservar la prueba de cinco ISO del PR #19 como otra carga.

## Medición externa y comparación

Para una referencia externa, `tools/bench-diskspd.ps1` usa exclusivamente archivos normales. Ejemplo de lectura (no modifica el ISO):

```powershell
./tools/bench-diskspd.ps1 -Drive H -Mode Read -ReadFile 'H:\ISOS\archivo.iso' -ReadThreads 1,2,4 -Seconds 20 -RestSeconds 90
```

En Read, los hilos arrancan en el mismo desplazamiento, como los lectores independientes. `-t4 -o1` representa cuatro solicitudes potenciales en vuelo, una por hilo. DiskSpd no hace BLAKE3 ni usa el pool del copiador. En Write, hay que indicar una letra de destino y el script crea un archivo propio en una carpeta nueva con GUID. Esa carpeta se elimina al acabar; no acepta un destino de disco físico ni un ISO como objetivo de escritura. `-Su` elimina caché de software sin agregar write-through. Con `-Curve` se guardan XML con intervalos de un segundo; sin él se guardan informes de texto y un CSV con las medianas que pudieron extraerse. La ejecución de DiskSpd y la curva física quedan pendientes en Windows.

Comparación física: la aplicación ya no permite desactivar los lectores independientes. Para comparar con la lectura compartida, usar una compilación anterior a este cambio (o `CopyOptions.IndependentSourceReads = false` desde código) con el mismo conjunto de archivos y carpetas de prueba vacías, primero sin VERIFY y luego con VERIFY como medición separada. `IndependentSourceReads` en el diagnóstico indica el modo realmente usado. Guardar los dos diagnósticos y comparar `CopyFinishedAt`, `SourceReadBytes`, `SourceHashBytes`, `DirectSourceReadBytes`, errores y tiempos por destino. Los datos de 11,64 GiB no fijan la velocidad de los SSD con 28,24 GiB; 14–26 s para G/I son escenarios, no un criterio de aceptación.

Coherencia entre lectores: cada lector registra el hash BLAKE3 de cada archivo en un registro compartido antes de enviar el cierre a su destino. El primero fija la referencia; los demás la comparan y, si difiere, la copia se detiene antes de que ese destino confirme el archivo. El primer destino puede haber confirmado ya una versión coherente del origen anterior al cambio, igual que en la lectura compartida. VERIFY sigue sincronizado entre destinos; este banco no lo cambia.
