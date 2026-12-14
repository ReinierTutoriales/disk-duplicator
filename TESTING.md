# Testing

El producto actual es exclusivamente C#/.NET/WinUI 3.

## Gate obligatorio

```powershell
dotnet restore dotnet/RepartoCopier.Core.Tests/RepartoCopier.Core.Tests.csproj
dotnet test dotnet/RepartoCopier.Core.Tests/RepartoCopier.Core.Tests.csproj -c Release --no-restore
dotnet restore dotnet/RepartoCopier.WinUI/RepartoCopier.WinUI.csproj -r win-x64
dotnet build dotnet/RepartoCopier.WinUI/RepartoCopier.WinUI.csproj -c Release -r win-x64 --no-restore
```

## Cobertura mínima de regresión

- Árbol de carpetas completo y carpetas vacías.
- Archivo individual sin copiar hermanos.
- FAN-OUT multibloque hacia varios destinos.
- Unicode y rutas Windows.
- Solapamientos origen/destinos y destino/destino.
- Conflictos archivo/carpeta y reparse points.
- Cálculo de espacio con reserva y granularidad de asignación.
- Recovery: journal/manifest, rewrites interrumpidos, backup, corrupción, estado legacy, `.part` huérfanos, lease exclusivo por destino y validación BLAKE3 física.
- Pausa, continuación, cancelación desde pausa, fallo aislado por destino y recuperación/reintento posterior de la rama fallida.
- Backpressure del pool compartido, liberación de referencias y aislamiento de destinos fallidos; el hot path actual no utiliza replay/spill.
- Gobernadores adaptativos: RAM por bytes, prefetch, backpressure y trabajo CPU-bound.
- Telemetría: source read/hash, buffer wait, FAN-OUT/backpressure, write, flush, commit, recovery y verify.

## Progreso por unidad en WinUI

Ejecutar `RepartoCopier.WinUI.exe --layout-check report.json` en Windows. La prueba usa datos sintéticos en los temas claro y oscuro. En 762 × 573 DIP, dos destinos USB al 5 % y al 12 % deben ocupar una fila completa. La barra debe medir al menos 6 DIP y la velocidad debe quedar dentro del margen inferior de la tarjeta. Con cinco destinos se comprueba el acceso a la última tarjeta mediante desplazamiento y al cruzar los 640 DIP en ambos sentidos.

Para la revisión manual, repetir con escalado del 125 % y del 150 %, cambiar el tamaño de la ventana durante la copia y comprobar pausa, reanudación y finalización independiente de las unidades. El informe automático registra el DPI real del equipo.

## Baseline de rendimiento congelado

El hot path actual es el baseline técnico. No cambiar tamaños de bloque, profundidad de prefetch, presupuesto de RAM, prioridad de proceso, afinidad CPU, concurrencia de verificación ni políticas de flush basándose únicamente en benchmarks virtualizados o en el nombre/tipo comercial del dispositivo.

Cualquier nueva optimización de rendimiento debe cumplir simultáneamente:

1. Mantener todos los invariantes de integridad y recovery.
2. Pasar el gate obligatorio y las pruebas de estrés existentes.
3. Mostrar una mejora repetible en hardware Windows físico o eliminar un cuello demostrado por telemetría.
4. No degradar de forma material otro escenario representativo.
5. Mantener límites duros de memoria/backpressure y cancelación segura.

La telemetría permanente se obtiene mediante `CopyJob.DiagnosticsSnapshot()` y debe ser la fuente principal para localizar el cuello antes de modificar el motor.

## Protocolo de benchmark físico

Ejecutar en Windows real. Para cada combinación origen/destino disponible (USB 3.x, SATA HDD/SSD, NVMe y almacenamiento interno), probar al menos estos perfiles de datos:

- **Secuencial grande:** uno o varios archivos suficientemente grandes para superar ampliamente caché/prefetch y observar throughput sostenido.
- **Mixto:** archivos pequeños, medianos y grandes con subdirectorios y carpetas vacías.
- **Small-file:** miles de archivos pequeños para ejercer metadata, commit y recovery.
- **Verificación:** activar explícitamente «Verificar contenido al terminar» (la UI la deja desactivada por defecto). Medir por separado copia, verificación y tiempo total; registrar también una corrida sin verificación. La verificación relee el origen y los archivos copiados; los omitidos por tamaño/fecha no se verifican al finalizar.
- **Contención:** cuando sea posible, destinos que compartan y que no compartan controlador/hub para distinguir límite del motor de límite del bus.

Para cada ejecución conservar:

- tiempo total y bytes copiados;
- throughput observado por destino y global;
- `CopyDiagnosticsSnapshot` completo;
- tipo de conexión física y si comparte controlador/hub;
- CPU y RAM del equipo;
- resultado final de verificación.

Antes de comparar dos cambios, usar el mismo dataset, origen, destinos, opciones y topología física. Repetir las mediciones para separar variación del sistema de una mejora real.

## Interpretación de cuellos

- `BufferWaitTime` alto con almacenamiento todavía ocioso: revisar presupuesto de RAM/prefetch.
- `FanoutWaitTime` alto o backlog por dispositivo sostenido: uno o más consumidores o el bus están imponiendo backpressure; no aumentar RAM automáticamente.
- `SourceHashTime` dominante respecto a lectura: investigar CPU/BLAKE3 antes de tocar I/O.
- `WriteTime` dominante: límite de destino/controlador/filesystem; confirmar con throughput físico.
- `DurableFlushTime`, `CommitTime` o `RecoveryTime` dominantes en small-file: optimizar metadata/durabilidad solo si se preserva el contrato transaccional.
- `VerificationBottleneck == Crc32C`: el checksum limita VERIFY; `StorageRead`: limita la lectura física; `Balanced`: ambas tasas de servicio están dentro de la banda del 15%. Usar además `VerifyCrc32CBytesPerSecond` y `VerifyReadBytesPerSecond`.

## Pruebas de fallo físico antes de release

Además del benchmark, validar desconexión de un destino, cancelación durante lectura/escritura/commit, pausa/reanudación prolongada, falta de espacio, paths Unicode/UNC y recuperación después de una interrupción. Ninguna mejora de rendimiento puede reducir estas garantías.

Las pruebas automatizadas cubren aislamiento lógico, cancelación, recovery y fallos de commit reproducibles. La desconexión física real de USB/SATA/NVMe y el comportamiento del controlador siguen siendo un gate de hardware: no deben considerarse sustituidos por mocks o CI.

## Validación de las correcciones de auditoría

- Cancelar durante el recorrido inicial y durante el hash de recuperación; comprobar que la UI vuelve a preparación y permite comenzar de nuevo.
- Cerrar con la X y con Menú → Salir durante preparación, copia, pausa y verify; la ventana espera a que termine la cancelación y se liberen los leases.
- Completar/cancelar una operación y usar **Nueva copia** sin reiniciar ni cargar un perfil.
- Con **Continuar ante error**, bloquear el reemplazo del primer archivo: conservar el antiguo, copiar el siguiente y mostrar el error en **Detalles**; después liberar el bloqueo y comprobar recuperación.
- Provocar fallo de apertura/lectura de un destino durante verify: mostrar fallo únicamente en ese destino; los demás deben completar la comprobación.
- Con **Apagar al terminar**, dejar abierto Ajustes/Acerca de al finalizar: los diálogos se serializan, sin excepción por dos ContentDialog simultáneos.
- Probar 100/125/150/200 % de escala y ventana reducida: los controles y el resumen siguen accesibles mediante desplazamiento.
- Comparar throughput y diagnósticos con v2.1.1 usando el protocolo físico anterior. Bloques, pool, colas y políticas de flush permanecen en el baseline.

El CI de Windows también publica el ejecutable, comprueba que la publicación es solo ese archivo, lo inicia desde una carpeta aislada que contiene únicamente ese archivo y comprueba su cierre normal. Esta prueba detecta dependencias omitidas del paquete descargable; no sustituye las pruebas visuales ni las de almacenamiento físico.
