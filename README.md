# SugusManager

Panel de control para PC con Windows, todo en una sola ventana: monitoriza el hardware, controla ventiladores e iluminación, configura periféricos, hace overclock con pruebas de estabilidad, ajusta Windows a tu gusto y pone **sonido de teclado mecánico y de ratón en todo Windows**.

SugusManager es la unión de dos apps anteriores: *Centro de Mando* (versiones 1.x de este repositorio) y *Teclazo* (sonidos de teclas).

## Qué hace

| Sección | Funciones |
|---|---|
| **Panel** | Temperatura y uso de CPU, GPU y RAM; red; discos; ventiladores. Cuentas atrás personalizables y el tiempo de tu localidad. |
| **Monitor** | Todos los sensores al detalle: núcleos, relojes, voltajes, potencias, discos NVMe/SATA. |
| **Ventiladores** | Velocidad de cada ventilador y control manual o por curva de temperatura. |
| **RGB** | Efectos y colores (con rueda de color) para los conectores RGB/ARGB de placas **ASUS Aura**. |
| **Periféricos** | Detecta automáticamente teclados, ratones, mandos y auriculares. Configura los compatibles (ver abajo) y controla el sonido: volumen, silencio y dispositivo de salida y entrada predeterminado. |
| **Sonido de teclas** | Cada tecla y cada clic suenan como un teclado mecánico o un ratón concreto, en cualquier programa. Usa packs de sonido con formato Mechvibes, con sonido al soltar la tecla, variación natural, volumen por separado para teclado y ratón, prueba de teclado y batería de los periféricos inalámbricos junto al reloj. En español e inglés. |
| **Overclock** | GPU NVIDIA (reloj, memoria, voltaje, límite de potencia y temperatura), ajustes del procesador (turbo, núcleos siempre despiertos, estados mínimo y máximo), planes de energía, prueba de estrés y guías de BIOS adaptadas a tu procesador y memoria. Liberar RAM. |
| **Procesos** | Lista de procesos por consumo y cierre rápido de lo que sobra. |
| **Arranque** | Programas que se abren al encender el PC: actívalos o desactívalos sin desinstalar nada. |
| **Limpieza** | Espacio libre de cada disco y borrado de temporales, cachés de sombreadores y navegadores, miniaturas, informes de errores, restos de Windows Update y papelera. |
| **Red** | Datos de la conexión, cambio de DNS (Cloudflare, Google, Quad9, AdGuard…), ping al router e internet, test de velocidad, IP pública y arreglos rápidos (vaciar DNS, renovar IP, restablecer la red). |
| **Windows** | Más de 50 funciones de Windows que puedes activar o desactivar: privacidad y anuncios, juegos, escritorio y barra de tareas, sistema y servicios. Botón de ajustes recomendados, punto de restauración, «deshacer mis cambios», reparación de Windows (SFC + DISM) y acceso directo a las herramientas del sistema. |
| **Ajustes** | Iniciar con Windows, cerrar a la bandeja, avisos de temperatura, idioma y aspecto (tema morado o de alto contraste). |

Todo se detecta solo al abrir la app: procesador, gráfica, placa, memoria, discos, ventiladores y periféricos.

Disponible en 10 idiomas: español, English, français, Deutsch, italiano, português, català, polski, русский y 简体中文. Se elige en la barra lateral o en Ajustes; la primera vez se usa el idioma de Windows.

Antes de cambiar cualquier ajuste de Windows o del procesador, la app guarda cómo estaba en `%APPDATA%\SugusManager`, así que siempre puedes volver atrás.

### Packs de sonido

La app trae 10 sonidos de teclado generados por ella misma, listos para usar. Este repositorio **no incluye grabaciones**: los packs de la comunidad de Mechvibes pertenecen a sus autores y la mayoría solo permiten uso personal. Para añadir grabaciones de teclados y ratones reales:

1. Consigue un pack con formato Mechvibes (un `.zip` con `config.json` y sus archivos de audio).
2. En **Sonido de teclas**, pulsa **Importar packs (.zip)** y elige el archivo.

Los packs importados se guardan en `%APPDATA%\SugusManager\Sonidos`. También puedes copiarlos a mano en la carpeta `Sonidos` que hay junto al ejecutable (`Sonidos\Teclado\<pack>` y `Sonidos\Mouse\<pack>`).

### Periféricos compatibles

| Tipo | Modelos | Qué se puede cambiar |
|---|---|---|
| Teclados magnéticos | AJAZZ y otras marcas con chip RongYuan (USB `3151`) | Punto de actuación, Rapid Trigger y zona muerta por tecla; efectos de iluminación |
| Ratones | VXE y otras marcas con chip Compx (USB `373B`) | DPI, frecuencia de sondeo, distancia de levantamiento y más |
| Logitech | Ratones y teclados G (por cable o receptor Lightspeed/Unifying/Bolt) | Iluminación RGB, DPI y batería |
| Razer | Ratones y teclados con Chroma | Iluminación RGB, brillo y DPI |
| Redragon y marcas con chip EVision | Teclados (USB `320F`) y ratones Redragon (M711, M908…) | Efecto, color, brillo y velocidad |
| SteelSeries | Rival 3, 100/110, 300, 600, Aerox 3, Apex 3 TKL | Color, brillo y efecto |

Los demás dispositivos aparecen como «Solo detección». Cierra el programa oficial de cada marca (G HUB, Synapse, SteelSeries GG…) mientras uses SugusManager, para que no se peleen por el control.

## Requisitos

- Windows 10 u 11 de 64 bits.
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64).
- WebView2 Runtime (viene con Windows 11).
- Para leer temperaturas y controlar ventiladores: el controlador [PawnIO](https://pawnio.eu/). La app avisa si falta.
- Para teclados AJAZZ: tener instalado el driver oficial de AJAZZ. SugusManager usa su servicio en segundo plano, pero no hace falta abrir la app de AJAZZ.

La app pide permisos de administrador al abrirse; sin ellos funciona en modo limitado (sin temperaturas de CPU, control de ventiladores ni overclock).

## Instalación

1. Descarga el `.zip` de la última versión en **Releases**.
2. Descomprímelo donde quieras y abre `SugusManager.exe`.

Los ajustes (ubicación del clima, cuentas atrás, curvas de ventiladores…) se guardan en `%APPDATA%\SugusManager\settings.json`, solo en tu PC. Si venías de Centro de Mando, la primera vez se copian sus ajustes automáticamente.

## Compilar desde el código

```bash
dotnet publish SugusManager/SugusManager.csproj -c Release -o publicar
```

`SugusManager/tools/servidor-pruebas.js` (Node) sirve la interfaz en un navegador con datos de ejemplo, para probar cambios sin abrir la app.

## Avisos

- El overclock y el control de ventiladores pueden dañar el hardware si se usan mal. Úsalos bajo tu responsabilidad.
- Para que los sonidos funcionen en todo Windows, la app escucha las pulsaciones de teclado y ratón. Solo se usan para reproducir el sonido: no se guardan ni se envían a ningún sitio.
- Proyecto no oficial: no está afiliado a AJAZZ, VXE, ASUS, NVIDIA, AMD ni Mechvibes.
- El tiempo procede de [Open-Meteo](https://open-meteo.com/); el test de velocidad usa los servidores de Cloudflare y la IP pública se consulta en ipify, solo cuando lo pides.

## Licencia

MIT. Consulta el archivo `LICENSE`.
