# Bodega — Inventory Assistant

Asistente de inventario para WhatsApp y consola web. Recibe preguntas en español sobre existencias, ventas y reposición, recuerda el contexto de la conversación y busca las cifras en SQLite. La demostración usa un catálogo ficticio de repuestos en Xela y Totonicapán.

[![CI](https://github.com/KevinYax11/inventory-assistant/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/KevinYax11/inventory-assistant/actions/workflows/ci.yml)

## Ejecutar en local

Con Docker y Docker Compose v2:

```sh
docker compose up --build -d
```

Abre [localhost:8080](http://localhost:8080). Docker crea la base SQLite en el volumen nombrado, bajo `/data/inventory.db`. Reiniciar el contenedor conserva los datos.

También puedes usar el SDK de .NET 10:

```sh
dotnet run --project src/InventoryAssistant --urls http://127.0.0.1:8080
```

La ejecución con el SDK crea `src/InventoryAssistant/.local/inventory.db`. Usa `INVENTORY_Database__Path` para cambiar la ruta. Una base nueva incluye existencias y ventas de dos días antes de la inicialización. Esas ventas dejan de aparecer en los períodos recientes conforme avanza el tiempo.

### Probar una conversación

1. `¿Cuántos FO-120 quedan en Xela?`
2. `¿Y en la otra sucursal?`
3. `¿Cuántos filtros de aceite quedan?`
4. `¿Qué debo reponer en Xela?`
5. `¿Qué se vendió más en los últimos 7 días?`

La segunda pregunta conserva el producto y cambia la sucursal. Una repregunta de ventas también permite cambiar el período. Si coinciden varios productos, el asistente pide su SKU para aclarar.

### Construir la imagen con un SDK ya instalado

```sh
dotnet publish src/InventoryAssistant -c Release -o .local/publish
docker build --target prebuilt --build-context published=.local/publish -t inventory-assistant-inventory .
docker compose up --no-build -d
```

## Pruebas y CI

GitHub Actions ejecuta las pruebas de integración de .NET en Linux y Windows y conserva los informes TRX durante siete días. Otro trabajo construye la imagen de producción y verifica los archivos de la consola, SQLite y una conversación de dos turnos. Meta y OpenRouter se simulan en las pruebas.

```sh
dotnet restore InventoryAssistant.sln --locked-mode
dotnet test InventoryAssistant.sln --configuration Release --no-restore
```

Con Docker Compose en ejecución y una base de demostración recién creada, verifica los endpoints HTTP con Node.js 22:

```sh
node tests/docker-smoke.mjs http://127.0.0.1:8080
```

## Conectar WhatsApp Cloud API

Usa un remitente de prueba de Meta y tus propios números de destinatario de prueba. Mantén desactivada la facturación para esta demostración. Consulta las [tarifas de Meta](https://developers.facebook.com/documentation/business-messaging/whatsapp/pricing/#free-tier-of-monthly-service-messages) para conocer las reglas de la cuenta.

1. Sigue la [guía de inicio de Meta](https://developers.facebook.com/documentation/business-messaging/whatsapp/get-started/) para crear una aplicación con el caso de uso de WhatsApp. En **API Setup**, elige el remitente de prueba, agrega tu número como destinatario y envía el mensaje inicial. Responde desde ese teléfono para abrir la ventana de atención. Guarda el **Phone number ID**.
2. Obtén el secreto de la aplicación y un token de acceso de prueba que permita enviar mensajes. Para una prueba prolongada, consulta el flujo de token de usuario del sistema de Meta. Genera un token aleatorio para verificar el webhook con `node -e "console.log(require('node:crypto').randomBytes(32).toString('hex'))"`.
3. Copia `.env.example` a `.env`, configura estas variables y ejecuta `docker compose up --build -d`. Si usas el SDK, carga las mismas variables en la terminal. Guarda los secretos de producción en el gestor de secretos de tu despliegue.

| Variable | Valor |
| --- | --- |
| `INVENTORY_WhatsApp__Enabled` | `true` |
| `INVENTORY_WhatsApp__AppSecret` | Secreto de la aplicación de Meta |
| `INVENTORY_WhatsApp__VerifyToken` | Token aleatorio de verificación |
| `INVENTORY_WhatsApp__AccessToken` | Token de acceso de WhatsApp |
| `INVENTORY_WhatsApp__PhoneNumberId` | Identificador del teléfono de prueba de Meta |
| `INVENTORY_WhatsApp__AllowedSenders` | Números de prueba separados por comas, con código de país y solo dígitos |
| `INVENTORY_WhatsApp__GraphVersion` | `v27.0` por defecto. Usa una versión admitida por tu aplicación de Meta |
| `INVENTORY_WhatsApp__ResponseLimit` | 800 intentos en 31 días móviles por defecto. Máximo 900 |

4. Expón la aplicación por HTTPS. Para una prueba local, [Cloudflare Quick Tunnels](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/) crea una URL temporal con `cloudflared tunnel --url http://127.0.0.1:8080`. Mantén la app y el túnel abiertos durante la prueba.
5. En el webhook de WhatsApp, configura `https://<tu-dominio>/webhooks/whatsapp`, usa el mismo token de verificación y suscribe el campo `messages`. Meta valida el callback y envía eventos firmados a esa ruta.
6. Desde el número autorizado, envía `¿Cuántos FO-120 quedan en Xela?` y luego `¿Y en la otra sucursal?`. Si falla, revisa los registros del servidor y WhatsApp Manager. El servicio responde a remitentes autorizados dentro de la ventana de atención con mensajes de texto sin plantilla.

## Interpretación opcional con OpenRouter

El intérprete local en español funciona sin cuenta. Para usar el modelo como respaldo:

1. Crea una clave en [OpenRouter](https://openrouter.ai/keys) y guarda `INVENTORY_OpenRouter__ApiKey` como secreto. Mantén desactivados los créditos y las recargas automáticas de la demostración.
2. Reinicia la aplicación. El chat web puede consultar el modelo cuando el intérprete local no resuelve una pregunta. Para habilitarlo en una prueba ficticia de WhatsApp, configura `INVENTORY_WhatsApp__AllowExternalModel=true` y reinicia.
3. La ruta `openrouter/free` solicita salida estructurada, proveedores que denieguen la recolección de datos y límites de precio en cero. La aplicación limita los intentos a 40 por día UTC y 15 por minuto por proceso, además de la [cuota del proveedor](https://openrouter.ai/collections/free-models/). Si recibe un límite de cuota, suspende temporalmente el respaldo y mantiene las consultas locales compatibles.

OpenRouter recibe la pregunta, los nombres y códigos de catálogo y el contexto sin identificadores de contacto ni cifras de existencias. Para probar un modelo externo, usa conversaciones ficticias. Revisa los [términos de WhatsApp Business](https://www.whatsapp.com/legal/business-solution-terms/) y el acuerdo del proveedor antes de enviar conversaciones reales.

## Arquitectura

```mermaid
flowchart LR
    Web[Consola web] --> API[ASP.NET Core]
    Meta[WhatsApp Cloud API] --> API
    API --> Conversation[Servicio de conversación]
    Conversation --> Local[Intérprete local]
    Conversation -. opcional .-> OpenRouter[OpenRouter]
    Conversation --> SQLite[(SQLite)]
    API --> Meta
```

- Las cifras proceden de consultas SQL de lectura predefinidas y parametrizadas. El modelo interpreta solicitudes y la aplicación ejecuta la consulta.
- El webhook valida la firma de Meta, el identificador del teléfono y la lista de remitentes. Deduplica mensajes en SQLite y conserva el contexto durante un máximo de 24 horas de inactividad, asociado a un identificador de remitente derivado con clave.
- Las instancias que comparten SQLite comparten el presupuesto de respuestas. Usar un remitente gratuito dedicado facilita controlar el consumo de la demo.
- Un rechazo temporal de Graph permite un reintento. Si se interrumpe una entrega de resultado incierto, el servicio registra el mensaje como procesado para evitar respuestas duplicadas.
- La consola expone un catálogo ficticio. Para servir existencias reales, protege las rutas con autorización.
