# Changelog

## v2.4.0 — destinos independientes, lecturas NVMe compartidas y progreso por destino adaptable

- Destinos independientes: al terminar de escribir, cada destino cierra su recuperación y libera su búfer sin esperar a los demás. Sin verificación final, «Copiado» indica que ya se soltó el bloqueo de esa unidad; con verificación, los bloqueos se mantienen hasta la comprobación conjunta.
- Origen NVMe con destinos NVMe en discos separados: las peticiones del mismo archivo, desplazamiento y longitud pueden compartir una lectura en curso o un bloque aún residente. Cada lector usa su propio búfer y valida su BLAKE3. Con el origen en otro disco, cada lector adelanta un bloque mientras calcula el hash.
- Pool FAN-OUT: corregida una carrera al liberar bloques compartidos; solo la última referencia devuelve el rango al pool, una vez por bloque.
- Memoria y telemetría: el índice de hashes solo existe con lectores independientes y el registro de rutas completadas solo con verificación. Nuevos `PeakCombinedBufferedBytes`, `CoalescedSourceBytes` y `ResidentSourceBytes`.
- Interfaz: las tarjetas «Por destino» vuelven a mostrarse y se adaptan al ancho; cada tarjeta se mide con su contenido y la barra y la velocidad no se recortan.
- Dependencias: Windows App SDK 2.7.0, WebView2 1.0.4370.26, Windows SDK BuildTools MSIX 1.7.261119100; herramientas de test Microsoft.Identity.Client y Extensions.Msal 4.93.0.

## v2.3.0 — .NET 11, robustez del motor y dependencias al día

- Origen truncado después del análisis: ahora se trata como origen cambiado y detiene todos los destinos, con lectura directa y con búfer por igual. Antes, con lectura directa a mitad de archivo fallaba con un error de argumento sin clasificar, y un origen ya truncado al abrirlo contaba como error de ese archivo con «Continuar si falla un archivo».
- Destino colgado: cuando la vigilancia lo marca como fallido, el error del archivo en curso ya no se cuenta dos veces ni sustituye el mensaje «El destino dejó de responder…». La limpieza del temporal se mantiene.
- Fin de la copia: si falla la construcción del resumen, la ventana sale igualmente del estado «en ejecución», desactiva Pausar y Cancelar, muestra el error y nunca ofrece el apagado que solo sigue a una copia correcta.
- Memoria: al terminar, cada búfer del motor se libera aunque otro informe una página retenida; antes, el primer error dejaba los demás búferes fijados en memoria hasta cerrar la aplicación.
- Plataforma: la aplicación pasa a .NET 11 (SDK 11.0.100, C# 15).
- Dependencias: Windows App SDK 2.6.5, Windows SDK BuildTools 10.0.28000.2957 (MSIX 1.7.261102100), Microsoft.Windows.AI.MachineLearning 2.5.96 y System.Numerics.Tensors 11.0.0; herramientas de test MSTest 4.5.3, Test SDK 18.12.0, OpenTelemetry 1.21.0, Microsoft.Identity.Client 4.92.0, Azure.Core 1.65.0, System.ClientModel 1.17.0 y Microsoft.Extensions/System.* 11.0.0. Se retira código sin uso del motor (`ResourceGovernor`).

## v2.2.3 — estabilidad con discos que fallan, impacto en el sistema y rendimiento por tipo de disco

Enfocado en HDD, SSD y NVMe, internos o en caja USB.

- Desconectar un destino con «Verificar» activado ya no marca como fallidos a los destinos sanos: el diario de recuperación de un destino caído no se puede escribir y eso ya no tumba la copia entera.
- Errores transitorios (disco ocupado, reinicio breve del puente USB, `ERROR_SEM_TIMEOUT`) se reintentan como máximo 90 s por bloque; después solo falla ese destino. Antes se reintentaban sin límite y un disco moribundo podía detener a todos.
- Vigilancia de destinos colgados: una escritura o un vaciado que no termina en 120 s marca ese destino como fallido y cancela la operación bloqueada; los demás siguen. Cerrar la ventana dos veces mientras cierra fuerza la salida.
- Con «Continuar si falla un archivo», un destino desconectado se marca una vez como «no disponible» en lugar de acumular un error por archivo.
- El renombrado final espera hasta unos 5 s si el antivirus retiene el temporal recién cerrado.
- Se pueden copiar archivos que otro programa mantiene abiertos para escritura (registros, correo, bases de datos); cualquier cambio durante la lectura sigue detectándose por hash.
- En carpetas destino cifradas (EFS) o comprimidas (NTFS), los archivos quedan cifrados o comprimidos como la carpeta.
- Nombres que solo difieren en mayúsculas en un origen sensible a mayúsculas se avisan antes de copiar.
- Rendimiento: un NVMe de origen con un destino (o más de 16) ya lee el bloque siguiente mientras se calcula el hash del actual; un NVMe cuya sonda de tipo de medio no responde conserva su perfil NVMe; el vaciado y la confirmación de cada archivo respetan el turno del disco (origen y destino en el mismo HDD sin saltos de cabezal); la reserva de espacio usa el volumen real del destino.
- Sistema: Windows no se suspende durante una copia (visible en `powercfg /requests`; la pantalla sí puede apagarse) y no limita la velocidad del proceso al minimizarlo; ambos se liberan al terminar. Minimizada, la ventana refresca cada 2 s. La memoria del búfer se devuelve al terminar. Se pueden arrastrar desde el Explorador el origen y las carpetas de destino.

## v2.2.2 — compatibilidad FAT/OneDrive, motor más ágil con archivos pequeños e integración con Windows 11

- Archivos de OneDrive, comprimidos con `compact`/CompactOS y deduplicados: ya no se rechazan como «reparse point». Solo se rechazan los enlaces reales (symlink, junction, punto de montaje, alias de aplicación).
- FAT32/exFAT: la omisión por tamaño y fecha tolera la precisión del sistema de archivos del destino (2 s en FAT, 10 ms en exFAT, exacta en NTFS/ReFS), como robocopy `/FFT`; antes, una memoria USB se recopiaba entera cada vez.
- FAT32: un archivo de 4 GiB o más se rechaza antes de copiar, con un mensaje claro, en lugar de fallar a mitad de la copia.
- Espacio libre: el disco de Windows conserva su reserva (1 %, 1–16 GiB); los demás discos solo 0,1 % (64 MiB–1 GiB), así una memoria USB se puede llenar.
- «Continuar si falla un archivo»: un archivo de origen bloqueado o ilegible es un error de ese archivo, no de toda la copia. Un origen que cambia durante la lectura o una unidad de origen que desaparece siguen deteniendo todo.
- Un destino que falló conserva su error al cancelar (antes pasaba a «Cancelado»); cancelar ya no suma errores de archivo falsos.
- Rutas de más de 260 caracteres conservan la E/S directa sin depender de la directiva de rutas largas de Windows.
- Un volumen montado en una carpeta se identifica como su propio disco.
- Una preparación fallida o cancelada no deja carpetas destino vacías. Los ajustes se guardan con un único reemplazo atómico.
- «Apagar al terminar» funciona sin nadie delante: cuenta atrás de 60 s que se puede cancelar.
- Windows 11: progreso en la barra de tareas (normal, en pausa, error), notificación al terminar si la ventana no está en primer plano, icono de la app en Alt+Tab, botones de la barra de título con el color del tema (y colores del sistema en alto contraste), los diálogos siguen un cambio de tema y se centran aunque la ventana esté minimizada.
- Accesibilidad: nombres para Narrador en Pausar/Continuar, Cancelar, Detalles, Nueva copia, la barra de progreso y cada botón «Quitar destino»; el resultado final se anuncia.
- Menos trabajo por refresco: textos solo se actualizan si cambian, el detalle de cada tarjeta cada 2 s, la velocidad de verificación sin crear un diagnóstico completo, el diálogo de resultados interpreta su plantilla una sola vez y agregar destinos ya no reconstruye la lista.
- Distribución: sigue siendo un único ejecutable sin nada al lado, ahora comprimido por dentro y precompilado (ReadyToRun): el `.exe` ocupa menos en disco, pero la descarga pesa más que en v2.2.1 (107,6 MB frente a 88,8 MB) porque el código precompilado es mayor y el zip ya no puede comprimirlo más y con símbolos incrustados; al arrancar borra las extracciones de versiones anteriores en %TEMP% que .NET dejaba acumuladas (~200 MB por versión), nunca la de una versión en ejecución. Windows App SDK 2.5.1, MSTest 4.5.1, `global.json`, manifiesto con DPI por monitor y montón segmentado, registro de fallos en `%LOCALAPPDATA%\RepartoCopier\errores.log`.
- Publicación: flujo permanente por etiqueta `vX.Y.Z` que compila el commit etiquetado, comprueba versión y revisión, prueba el arranque, adjunta la atestación de procedencia y no escribe en `main`.
- Motor, muchos archivos pequeños:
  - Preparación: el origen se lista una vez por carpeta, con una consulta de metadatos por archivo en lugar de tres. Cada destino se lee con un listado por carpeta que la copia toca, en lugar de dos recorridos de existencia, la validación ruta a ruta y el cálculo de espacio archivo a archivo. La recuperación solo examina la carpeta temporal si contiene algo.
  - Escritura: el temporal se crea con un solo handle (sin buffer y con su reserva de espacio), sin el borrado previo ni el cierre y reapertura. La carpeta temporal y las carpetas ya validadas quedan en caché, y la fecha y el tamaño se fijan y leen sobre el mismo handle antes de un único vaciado a disco.
  - Archivos omitidos: comprobarlos de nuevo durante la copia cuesta una consulta en lugar de recorrer la ruta.
  - Verificación: un único búfer fijo de 8 MiB por pasada en lugar de uno por archivo.
  - Hilos reservados por destino para que las escrituras síncronas no frenen la lectura del origen.
  - El presupuesto de control ya no serializa el paso entre archivos cuando la memoria del equipo está alta.
  - El bloqueo en RAM del búfer compartido funciona de verdad: antes fallaba sin avisar.
  - Un lector cuyo destino ya falló deja de leer.

## v2.2.1 — motor adaptativo por origen, interfaz Windows 11 y diálogos con tema

- Motor: el modo de lectura se elige por el origen. SSD NVMe local con 2–16 destinos → lectores independientes en paralelo. SSD o HDD SATA, USB, red o desconocido → un lector compartido que lee el origen una vez para todos los destinos, con el bloque siguiente ya en lectura mientras se hashea y entrega el actual (como máximo una lectura en curso). Medido en hardware real: leer un HDD USB por turnos para 3 NVMe daba ~35 MB/s por destino (el HDD a 108 MB/s repartido entre 3); el lector compartido entrega la velocidad completa del HDD a cada uno. Se elimina la lectura por turnos.
- Motor: los lectores acuerdan el hash BLAKE3 de cada archivo antes de enviar el cierre a su destino; un origen que cambia entre lecturas detiene la copia antes de que un segundo destino confirme contenido distinto. Se elimina el riesgo documentado del prototipo.
- Motor: la comprobación final del árbol de origen se ejecuta una vez en lugar de una por lector. Un archivo existente que cambia tras la comprobación rápida ahora falla solo ese destino.
- Diagnóstico (esquema 5): `IndependentSourceReads` registra el modo realmente usado.
- UI: la omisión rápida por tamaño y fecha es la política fija para archivos existentes; se eliminan el selector, el diálogo de conflictos y la fase de comparación de contenido de la interfaz. La lectura independiente es fija (sin casilla).
- UI: iconos de estado Segoe Fluent rellenos (completado, error, aviso) en capas con pinceles de tema, que siguen el tema claro/oscuro sin código; tarjetas por destino con enlaces compilados `x:Bind` que solo notifican cambios reales; una sola pasada por las instantáneas en cada refresco de 250 ms.
- UI: diseño adaptable (márgenes 12/16, ancho máximo legible, botones solo con icono en ventanas estrechas), menú nativo con atajos Ctrl+O/Ctrl+S, Ctrl+Enter para iniciar, iconos Segoe Fluent con color de estado, tarjetas por destino con barra de progreso propia.
- UI: los diálogos (Ajustes, Acerca de, Apagar, Resultados) pasan de TaskDialog Win32, que no tiene modo oscuro, a ventanas WinUI propias: separadas de la app, modales y con propietario, ajustadas al contenido y con el tema claro/oscuro de la app, estilo de diálogo de Windows 11, botón principal en acento y Esc para cerrar. Resultados muestra todos los destinos en una lista desplazable. La comprobación de layout de la CI abre cada diálogo en ambos temas.
- Coherencia: si el origen cambia durante la copia (contenido, tamaño, fecha o árbol), ningún destino queda como terminado; un destino ya caído conserva su error real; un diálogo nunca se cierra dos veces; la lectura anticipada no retiene un bloque ya leído si el búfer está lleno.
- Limpieza: se eliminan código y parámetros sin uso.

## Desarrollo entre v2.1.1 y v2.2.1 (publicado en v2.2.1)

Historial de los cambios intermedios. Varias decisiones de esta etapa se sustituyeron dentro de la propia v2.2.1: los diálogos Task Dialog Win32 pasaron a ventanas WinUI con tema, desapareció el diálogo de conflictos (política fija de omitir por tamaño y fecha) y la lectura independiente dejó de ser un modo de prueba.

- Motor: modo de prueba explícito de lectura y pool independientes por destino para origen NVMe/SATA sólido, de 2 a 16 destinos. Presupuesto conjunto máximo de 256 MiB; la ruta compartida continúa por defecto. La telemetría JSON distingue modos y contabiliza las relecturas físicas; VERIFY continúa conjunto.

- UI: Ajustes, Acerca de, confirmación de apagado y resultados dejan de usar ContentDialog dentro de la ventana compacta. Comparten TaskDialogIndirect con conflictos, propietario explícito, cierre/cancelación seguros y marshalling de callbacks protegido. Acerca de conserva enlaces; Ajustes conserva tema y persistencia; resultados recorren todos los destinos en páginas de tres y exportan el JSON completo. Apagado exige elegir Apagar y conserva No apagar por defecto.
- Ventana principal: tamaño inicial en área cliente (720×320 DIP), mínimo de área cliente (540×320 DIP) limitado al área de trabajo del monitor y actualizado al mover/cambiar DPI. El contenido deja de tener un máximo fijo de 720; las métricas y el detalle pueden envolver texto. No se fija un máximo que impida ampliar la ventana.
- CI: prueba real del EXE con --layout-check (preparación/copia a tres tamaños, temas claro/oscuro, alcance de botones y ajuste de etiquetas, propiedad/modalidad y límites de diálogos nativos y paginación). Informe adjunto en Actions. Se valida el DPI real del runner; las conversiones 100/125/150/200 % se prueban aparte. No sustituye inspección física de contraste, píxeles ni monitores mixtos. Sin cambios al motor de copia.

- Archivos existentes: nueva elección explícita «Omitir por tamaño y fecha (rápido)». Consulta tamaño y fecha UTC exacta, sin leer payload; omite coincidencias y autoriza reemplazar los demás existentes. No acredita igualdad de contenido y conserva la opción estricta. Se revalidan las coincidencias antes de omitirlas y se mantiene el rechazo de archivos aparecidos después de la preparación. El diálogo conserva Cancelar por defecto y no guarda autorizaciones en perfiles.
- UI: «Apagar al terminar» recibe una columna Auto con su ancho de contenido; la columna de velocidad ocupa el espacio restante. Evita que el texto del checkbox se recorte cuando crecen los contadores.

- Comparación de existentes: se sustituye el hash completo previo por comparación exacta de bytes por bloques, con una sola lectura del origen por bloque, salida temprana de destinos distintos y workspace fijo de 8 MiB. Los idénticos se comparan completos. Progreso y lectura de comparación separados de COPY; pausa y cancelación se atienden durante las lecturas. El diálogo de conflictos pasa a TaskDialogIndirect Win32 con ventana propia, propietario explícito y Cancelar por defecto.

- Archivos existentes: se elimina la casilla «Omitir iguales» y los booleanos `SkipSame`/`SkipExisting`. El plan lleva una única política opcional (`ExistingFilePolicy`: conservar, reemplazar distintos o reemplazar todos); un valor desconocido se rechaza antes de tocar nada. Sin política y con archivos existentes, el preflight aborta antes de modificar nada (`ExistingFilesConflictException`) y la aplicación pregunta. Si la recuperación restaura un archivo (backup de un reemplazo interrumpido), se vuelve a comprobar tras restaurarlo: con política se aplica a ese archivo y sin política se pregunta. El preflight solo comprueba existencia, sin hashear; los checkpoints del journal ya no deciden qué se omite, así que la comparación de contenido (tamaño y BLAKE3, sin exigir la misma fecha) ocurre una sola vez, en la fase visible «Comprobando archivos existentes…». El commit solo reemplaza archivos que existían al preparar la copia (`AtomicFileCommit.Commit` exige `allowReplace`). Los perfiles pasan a la versión 2 y dejan de guardar `skipExisting`; los de versión 1 se migran y nunca autorizan reemplazos. Sustituye la parte de «Omitir iguales» de la entrada «Preparación de copia nueva».

- Preparación de copia nueva: «Omitir iguales» desactivado evita el hash completo del origen y de cada destino anterior en recovery, y deja de omitir archivos por checkpoints antiguos. La elección efectiva de CopyOptions se respeta también si difiere del plan. Conserva leases, limpieza de temporales y restauración de backups; reinicia el journal para que los checkpoints correspondan a los commits de la nueva corrida. Con SkipSame activo se conserva la validación de contenido.

- Verificación final opcional desde WinUI, desactivada inicialmente para medir y usar COPY sin la relectura final. Se conserva la verificación completa al seleccionarla y la elección en perfiles. Los indicadores distinguen Copiado de Verificado; el diagnóstico SchemaVersion 3 añade VerificationRequested, sin alterar los contadores reales. No cambia el motor de escritura, pool, hash del origen, flush, commit ni recovery.

- Diagnóstico JSON `SchemaVersion` 2, solo instrumentación: identificación del disco físico por destino (`DeviceId`, `PhysicalDeviceNumber`, bus, tipo de medio, extraíble, disco compartido), `WriteTime`, `DurableFlushes` y `DurableFlushTime` acumulados por destino, marcas de fase (`PhaseMarks`), `CopyFinishedAt`/`VerifyFinishedAt`, duraciones y `Outcome`. Los destinos cancelados o fallidos conservan su estado y nunca reciben marca de finalización. `MeasurementNotes` documenta qué tiempos incluyen esperas y cuáles son acumulados entre destinos.
- El SHA del commit se incorpora al compilar (`BuildRevision`, desde `SourceRevisionId`; la CI pasa el SHA del commit descargado (merge provisional en PR, commit de main en push) y los builds locales lo leen de git). `ApplicationVersion` se conserva.
- Sin cambios en QD, bloques, pool, lectura, escritura ni planificación de VERIFY.

## v2.1.1 — 2026-09-16

- FAN-OUT productivo simplificado al modelo compartido: una lectura del origen, bloques de 8 MiB con refcount y pool activo de 256 MiB para todos los destinos.
- Eliminadas del camino productivo las capas de replay, staging por rama, aislamiento por copia privada y exploración adaptativa de queue depth.
- Escritura por destino alineada con el enfoque estable de ExtremeCopy: una operación física en vuelo por dispositivo, `SEQUENTIAL_SCAN`, `NO_BUFFERING` cuando es elegible y fallback buffered seguro; la ruta de destino ya no usa `OVERLAPPED`.
- Recuperación de I/O transitorio sin el corte arbitrario de tres fallos consecutivos, manteniendo cancelación y fallo inmediato para errores no transitorios.
- Verificación streaming con workspace fijo de 8 MiB: relee origen y destinos completados por el mismo offset, compara CRC32C inmediatamente y no conserva historial CRC durante COPY.
- Retry/fallback de verificación convertido a flujo iterativo para evitar crecimiento recursivo de pila.
- Progreso, velocidad y ETA de COPY usan el mismo avance lógico del destino más atrasado; VERIFY expone velocidad lógica y ETA independientes.
- WinUI compactada con Compact Density oficial, `TitleBar` nativo, Mica, barra global gruesa, destinos horizontales autoajustados y verificación siempre activa sin toggle visible.
- Ventana principal reducida y árbol visual aligerado; refresco de telemetría limitado a 4 Hz para minimizar trabajo del UI thread durante las copias.
- Producto C#/.NET-only validado en Core Release, WinUI Release x64 y publicación self-contained.
## v2.1.0 — 2026-09-15

- FAN-OUT productivo unificado alrededor de `SharedBlock`, replay por rama lenta y tamaño de transferencia adaptativo; eliminadas capas intermedias sin consumidor productivo.
- Direct I/O `NO_BUFFERING + SEQUENTIAL_SCAN + OVERLAPPED` integrado para source, destinos y verify cuando la topología/alineación es elegible, con fallback buffered seguro.
- Escrituras full-block por offset explícito con multi-block in-flight y QD adaptativo por dispositivo; el antiguo QD2 fijo permanece eliminado.
- Replay por rama lenta limitado a un dispositivo físicamente distinto demostrado con identidad exacta, con entrada/salida sostenidas e histéresis para evitar spill por picos momentáneos.
- Reintentos buffered gobernados por clasificación explícita de errores transitorios; errores permanentes dejan de consumir retries inútiles.
- Verificación unificada en CRC32C/Castagnoli, incluida nomenclatura de código/telemetría, aceleración hardware, fallback software y clasificación `VerificationBottleneck`.
- Recovery endurecido frente a rewrites interrumpidos de journal/manifest, cleanup post-commit fallido, `.part` huérfanos y concurrencia entre procesos mediante lease exclusivo por destino sin romper migración de estado legacy.
- Fallo de una rama FAN-OUT aislado y recuperable sin corromper ni detener ramas sanas; cancelación desde pausa desbloquea correctamente las esperas.
- La UI fuerza throughput global y por destino a `0.0 B/s` mientras el trabajo está pausado, sin mostrar velocidad residual del promedio anterior.
- `StorageWritePolicy`, `FanoutPerformancePolicy` y `ExplicitOffsetWriter` eliminados tras quedar reemplazados por las rutas productivas únicas.
- `AppLogo.png` regenerado desde el ICO válido con transparencia real en los bordes y estructura PNG íntegra.
- Documentación y CI sincronizados con la arquitectura productiva actual.

## v2.0.0 — 2026-09-12

RepartoCopier 2.0.0 establece el nuevo baseline nativo de Windows en C#/.NET 10 + WinUI 3 y reemplaza por completo la implementación activa anterior en Rust.

### Motor de copia

- FAN-OUT como único modo de copia: una lectura del origen alimenta simultáneamente a todos los destinos activos.
- Preservación exacta de la carpeta raíz seleccionada, jerarquía completa y carpetas vacías.
- Buffers compartidos con conteo de referencias para evitar releer el origen por destino.
- Prefetch de origen, presupuesto de RAM y backpressure por destino adaptativos.
- Escrituras asíncronas secuenciales, preallocation en archivos grandes y reintentos controlados.
- `WriteThrough` selectivo para archivos de un solo chunk; archivos grandes conservan una escritura cached secuencial con flush durable final.
- BLAKE3 paralelo (`UpdateWithJoin`) en bloques multi-megabyte, manteniendo igualdad exacta con la ruta serial.

### Integridad y recuperación

- Verificación BLAKE3 física de los destinos.
- Recovery transaccional mediante manifest/journal fuera del árbol copiado.
- `.part`/backup y commit endurecidos.
- Detección de mutaciones del árbol de origen durante la operación.
- Rechazo fail-closed de symlinks, junctions, reparse points y solapamientos peligrosos.
- Pausa, reanudación y cancelación sin bloquear ThreadPool.

### Telemetría y rendimiento

- `CopyJob.DiagnosticsSnapshot()` mide lectura/hash del origen, espera de RAM, FAN-OUT, cola, escritura, flush durable, commit, recovery y verificación.
- Gobernador de CPU basado en carga real del proceso para trabajo de hashing/verificación.
- Baseline de rendimiento congelado: futuras optimizaciones requieren evidencia reproducible en hardware físico y no pueden degradar integridad ni otros escenarios representativos.

### Interfaz y plataforma

- C# 14 / .NET 10.
- WinUI 3 + XAML y Windows App SDK 2.4.
- Windows 10 2004 (19041) o posterior, x64.
- Pickers y comportamiento visual nativos de Windows.

### Validación

- Suite Core Release completa aprobada.
- Stress FAN-OUT, pausa/reanudación, prefetch, recovery, árboles densos, BLAKE3 y ruta WriteThrough.
- Build WinUI Release x64 con 0 warnings y 0 errores en el gate de integración.

La versión histórica v1.4.3 permanece intacta y publicada como referencia de la generación anterior.
