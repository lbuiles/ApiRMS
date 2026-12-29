using HotChocolate;
using Microsoft.AspNetCore.Http;
using RmsErp.Api.Data;
using RmsErp.Api.Services;
using HotChocolate.Authorization;
using System;
using System.Threading.Tasks;
using RmsErp.Api.Models.Tracker;
using RmsErp.Api.Models.Clientes;
using Microsoft.EntityFrameworkCore;

namespace RmsErp.Api.Mutations.Tracker
{
    // --- DTOs / INPUTS ---
    public record ProyectoInput(
        string LineaNegocio,
        string Codigo,
        string Nombre,
        Guid? ClienteId,
        string? ClienteNombre,
        string? SupervisorCliente,
        Guid? ResponsableId,
        decimal ValorOC,
        DateTime? FechaAsignacion,
        DateTime? FechaRespuestaCliente,
        Guid? DirectorId = null
    );

    public record ProyectoUpdateInput(
        string Nombre,
        Guid? ResponsableId,
        string? SupervisorCliente,
        DateTime? FechaRespuestaCliente,
        string? Contratista,
        Guid? EjecutorInternoId,
        string? Polizas,
        string? CentroDeCostos,
        DateTime? FechaSolicitudPermisos,
        DateTime? FechaVisitaTecnica,
        DateTime? FechaEnvioPermiso,
        DateTime? FechaAprobacionPermisos,
        DateTime? FechaEnvioPresupuesto,
        DateTime? FechaAprobacionPresupuesto,
        DateTime? FechaInicioActividades,
        DateTime? FechaInicioObra,
        DateTime? FechaTentativaFin,
        DateTime? FechaFinalizacionActividades,

        // Checklists
        bool DossierEntregado,
        bool LiquidacionTerminada,
        bool FacturacionCompletada,
        bool CierreTecnicoAprobado,

        // Financiero
        string? NumeroOC,
        decimal ValorOC,
        decimal ValorGasto,
        decimal ValorFacturado,
        decimal CostoRealTotal,

        string? EstadoForzado,

        // Opcional: si el front no lo envía (versión anterior en caché), el director no se toca
        Optional<Guid?> DirectorId,

        // true = Finalizado Total, false = reabrir. Si no se envía, el proyecto queda como estaba
        Optional<bool?> Cerrar
    );

    public record AlertaGerenciaResultado(int Notificados, bool CorreoEnviado);

    public record ObservacionInput(
        Guid ProyectoId,
        Guid UsuarioId,
        string ObservacionTexto
    );

    [ExtendObjectType("Mutation")]
    [Authorize]
    public class ProyectoMutation
    {
        // Tipos de notificación del Tracker (el front los usa para abrir el proyecto)
        public const string TipoAsignado = "proy_asignado";
        public const string TipoEstado   = "proy_estado";
        public const string TipoBitacora = "proy_bitacora";
        public const string TipoAlerta   = "proy_alerta";

        /// <summary>Avisa al nuevo director y al nuevo responsable, salvo que se hayan asignado a sí mismos.</summary>
        private static async Task NotificarAsignacionAsync(Proyecto proyecto, Guid actorId, NotificacionHelperService notificaciones,
            bool avisarDirector = true, bool avisarResponsable = true)
        {
            async Task Avisar(Guid? usuarioId, string rol)
            {
                if (!usuarioId.HasValue || usuarioId == actorId) return;
                await notificaciones.CrearSinRepetirAsync(
                    new[] { usuarioId.Value }, TipoAsignado,
                    $"Te asignaron como {rol} del proyecto {proyecto.Codigo} — {proyecto.Nombre}.",
                    proyecto.Id, TimeSpan.FromMinutes(1));
            }

            if (avisarDirector) await Avisar(proyecto.DirectorId, "director");
            // Si es la misma persona recibe un solo aviso
            if (avisarResponsable && !(avisarDirector && proyecto.ResponsableId == proyecto.DirectorId))
                await Avisar(proyecto.ResponsableId, "responsable");
        }

        /// <summary>Director y responsable del proyecto, sin repetir y sin quien hizo el cambio.</summary>
        private static Guid[] Equipo(Proyecto proyecto, Guid actorId) =>
            new[] { proyecto.DirectorId, proyecto.ResponsableId }
                .Where(id => id.HasValue && id.Value != actorId)
                .Select(id => id!.Value)
                .Distinct()
                .ToArray();

        /// <summary>Deja en la bitácora quién salió y quién entró cuando cambia el director o el responsable.</summary>
        private static async Task RegistrarCambioEquipoAsync(ApplicationDbContext context, Guid proyectoId, Guid actorId,
            string rol, Guid? anterior, Guid? nuevo)
        {
            if (anterior == nuevo || actorId == Guid.Empty) return;
            var nombres = await context.Usuarios
                .Where(u => u.Id == anterior || u.Id == nuevo)
                .ToDictionaryAsync(u => u.Id, u => u.Nombre);
            string Nombre(Guid? id) => id.HasValue && nombres.TryGetValue(id.Value, out var n) ? n : "Sin asignar";

            context.ProyectoObservaciones.Add(new ProyectoObservacion
            {
                ProyectoId    = proyectoId,
                UsuarioId     = actorId,
                Observacion   = $"Cambio de {rol}: {Nombre(anterior)} → {Nombre(nuevo)}.",
                FechaRegistro = DateTime.UtcNow
            });
        }

        /// <summary>Los cuatro documentos del paso "Auditoría y Cierre".</summary>
        private static bool DocumentosDeCierreListos(Proyecto p) =>
            p.DossierEntregado && p.LiquidacionTerminada && p.FacturacionCompletada && p.CierreTecnicoAprobado;

        private static string EstadoLegible(string? estado) => estado switch
        {
            "PENDIENTE"              => "Pendiente",
            "PENDIENTE_PRELIMINARES" => "Preliminares",
            "EN_EJECUCIÓN"           => "En ejecución",
            "FINALIZADO_PARCIAL"     => "Finalizado parcial",
            "FINALIZADO_TOTAL"       => "Finalizado Total",
            _                        => estado ?? "—"
        };

        [Authorize(Policy = "proyectos.crear")]
        public async Task<Proyecto> AddProyecto(
            ProyectoInput input,
            [Service] ApplicationDbContext context,
            [Service] IHttpContextAccessor http,
            [Service] NotificacionHelperService notificaciones)
        {
            // ─── Resolver ClienteId ───────────────────────────────────────────────
            // El Angular puede enviar el UUID (selector) o un nombre libre (texto libre).
            // En modo texto libre, ClienteId llega nulo y ClienteNombre trae la razón social.
            Guid resolvedClienteId;

            if (input.ClienteId.HasValue && input.ClienteId.Value != Guid.Empty)
            {
                resolvedClienteId = input.ClienteId.Value;
            }
            else if (!string.IsNullOrWhiteSpace(input.ClienteNombre))
            {
                var nombre = input.ClienteNombre.Trim();

                // Buscar cliente existente por RazonSocial (insensible a mayúsculas)
                var clienteExistente = await context.Clientes
                    .FirstOrDefaultAsync(c => c.RazonSocial.ToLower() == nombre.ToLower());

                if (clienteExistente != null)
                {
                    resolvedClienteId = clienteExistente.Id;
                }
                else
                {
                    // Crear cliente mínimo con el nombre provisto
                    var nuevoCliente = new Cliente
                    {
                        RazonSocial      = nombre,
                        Nit              = "N/A",
                        UsuarioCreacion  = "SISTEMA"
                    };
                    context.Clientes.Add(nuevoCliente);
                    await context.SaveChangesAsync();
                    resolvedClienteId = nuevoCliente.Id;
                }
            }
            else
            {
                throw new GraphQLException("Se requiere clienteId o clienteNombre para crear un proyecto.");
            }
            // ─────────────────────────────────────────────────────────────────────

            var nuevoProyecto = new Proyecto
            {
                LineaNegocio         = input.LineaNegocio,
                Codigo               = input.Codigo,
                Nombre               = input.Nombre,
                ClienteId            = resolvedClienteId,
                SupervisorCliente    = input.SupervisorCliente,
                DirectorId           = input.DirectorId,
                ResponsableId        = input.ResponsableId,
                ValorOC              = input.ValorOC,
                FechaAsignacion      = input.FechaAsignacion ?? DateTime.UtcNow,
                FechaRespuestaCliente = input.FechaRespuestaCliente,
                Estado               = "PENDIENTE"
            };

            context.Proyectos.Add(nuevoProyecto);
            await context.SaveChangesAsync();

            var actorId = ProyectoAcceso.Contexto(http).usuarioId;
            await NotificarAsignacionAsync(nuevoProyecto, actorId, notificaciones);
            await EnviarCorreoProyectoCreadoAsync(context, nuevoProyecto, actorId);
            return nuevoProyecto;
        }

        /// <summary>
        /// Único correo automático del Tracker (semana 53, punto 4.9): al crear el proyecto avisa a gerencia
        /// (Director General y Gerente de Proyectos, permiso proyectos.gerente), al director y al responsable.
        /// Es un solo mensaje para todos. Si falla, el proyecto queda creado igual.
        /// </summary>
        private static async Task EnviarCorreoProyectoCreadoAsync(ApplicationDbContext context, Proyecto proyecto, Guid actorId)
        {
            try
            {
                var destinatarios = (await context.Usuarios
                        .Where(u => u.Estado == "ACTIVO" && (
                            u.Id == proyecto.DirectorId || u.Id == proyecto.ResponsableId ||
                            u.UsuarioPermisos.Any(up => up.Permiso.Slug == "proyectos.gerente")))
                        .Select(u => u.Email)
                        .ToListAsync())
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Select(e => e.Trim().ToLowerInvariant())
                    .Distinct()
                    .ToList();
                if (destinatarios.Count == 0) return;

                var nombres = await context.Usuarios
                    .Where(u => u.Id == proyecto.DirectorId || u.Id == proyecto.ResponsableId || u.Id == actorId)
                    .ToDictionaryAsync(u => u.Id, u => u.Nombre);
                string Nombre(Guid? id) => id.HasValue && nombres.TryGetValue(id.Value, out var n) ? n : "Sin asignar";
                var cliente = await context.Clientes.Where(c => c.Id == proyecto.ClienteId).Select(c => c.RazonSocial).FirstOrDefaultAsync();

                var payload = new
                {
                    codigo            = proyecto.Codigo,
                    nombre            = proyecto.Nombre,
                    division          = EtiquetaDivision(proyecto.LineaNegocio),
                    cliente           = cliente ?? "Sin cliente",
                    supervisorCliente = proyecto.SupervisorCliente ?? "",
                    director          = Nombre(proyecto.DirectorId),
                    responsable       = Nombre(proyecto.ResponsableId),
                    creadoPor         = Nombre(actorId),
                    fechaAsignacion   = $"{proyecto.FechaAsignacion:dd/MM/yyyy}",
                    enlace            = $"https://rmscolombia.com/proyectos/{proyecto.LineaNegocio}?proyecto={proyecto.Id}",
                    destinatarios
                };

                using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var body = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
                using var resp = await httpClient.PostAsync("http://erp-n8n:5678/webhook/proyecto-creado", body);
                Console.WriteLine(resp.IsSuccessStatusCode
                    ? $"Correo de proyecto creado {proyecto.Codigo}: recibido por n8n para {destinatarios.Count} destinatario(s)"
                    : $"n8n respondió {(int)resp.StatusCode} al crear {proyecto.Codigo} (¿flujo 'proyecto-creado' inactivo?)");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"No se pudo enviar el correo de proyecto creado {proyecto.Codigo}: {ex.Message}");
            }
        }

        private static string EtiquetaDivision(string linea) => linea switch
        {
            "civiles"            => "Construcción",
            "energia"            => "Energía",
            "telecomunicaciones" => "O&M Telecomunicaciones",
            _                    => linea
        };

        /// <summary>
        /// Actualiza únicamente el Nombre del proyecto, sin depender de la validez
        /// del resto de ProyectoUpdateInput (usado por el botón rápido "Editable"
        /// en Identificación del Proyecto). Requiere el mismo permiso que editar.
        /// </summary>
        [Authorize(Policy = "proyectos.editar")]
        public async Task<Proyecto?> ActualizarNombreProyecto(
            Guid id,
            string nombre,
            [Service] ApplicationDbContext context,
            [Service] IHttpContextAccessor http)
        {
            // Seguridad: solo el director o el responsable del proyecto, o un gerente
            await ProyectoAcceso.ValidarProyectoAsync(context, http, id);

            if (string.IsNullOrWhiteSpace(nombre))
                throw new GraphQLException("El nombre del proyecto no puede quedar vacío.");

            var proyecto = await context.Proyectos.FindAsync(id);
            if (proyecto == null) return null;

            proyecto.Nombre = nombre.Trim();
            await context.SaveChangesAsync();
            return proyecto;
        }

        [Authorize(Policy = "proyectos.editar")]
        public async Task<Proyecto?> UpdateProyecto(
            Guid id,
            ProyectoUpdateInput input,
            [Service] ApplicationDbContext context,
            [Service] IHttpContextAccessor http,
            [Service] NotificacionHelperService notificaciones)
        {
            // Seguridad: solo el director o el responsable del proyecto, o un gerente
            await ProyectoAcceso.ValidarProyectoAsync(context, http, id);

            var proyecto = await context.Proyectos.FindAsync(id);
            if (proyecto == null) return null;

            var directorNuevo = input.DirectorId.HasValue ? input.DirectorId.Value : proyecto.DirectorId;
            ProyectoAcceso.ValidarCambioEquipo(http, proyecto, directorNuevo, input.ResponsableId);

            // Valores anteriores, para notificar solo si cambian
            var directorAnterior    = proyecto.DirectorId;
            var responsableAnterior = proyecto.ResponsableId;
            var estadoAnterior      = proyecto.Estado;
            var documentosAntes     = DocumentosDeCierreListos(proyecto);

            // ==========================================
            // 1. ACTUALIZACIÓN DE DATOS BÁSICOS
            // ==========================================
            proyecto.Nombre               = input.Nombre;
            proyecto.DirectorId           = directorNuevo;
            proyecto.ResponsableId        = input.ResponsableId;
            proyecto.SupervisorCliente    = input.SupervisorCliente;
            proyecto.Contratista          = input.Contratista;
            proyecto.EjecutorInternoId    = input.EjecutorInternoId;
            proyecto.Polizas              = input.Polizas;
            proyecto.CentroDeCostos       = input.CentroDeCostos;

            proyecto.NumeroOC             = input.NumeroOC;
            proyecto.ValorOC              = input.ValorOC;
            proyecto.ValorFacturado       = input.ValorFacturado;

            // Gastos REQ y Costos OTs editables manualmente (solicitado en revisión)
            proyecto.ValorGasto     = input.ValorGasto;
            proyecto.CostoRealTotal = input.CostoRealTotal;

            // Checklists de cierre
            proyecto.DossierEntregado       = input.DossierEntregado;
            proyecto.LiquidacionTerminada   = input.LiquidacionTerminada;
            proyecto.FacturacionCompletada  = input.FacturacionCompletada;
            proyecto.CierreTecnicoAprobado  = input.CierreTecnicoAprobado;

            // Fechas
            proyecto.FechaRespuestaCliente      = input.FechaRespuestaCliente;
            proyecto.FechaSolicitudPermisos     = input.FechaSolicitudPermisos;
            proyecto.FechaVisitaTecnica         = input.FechaVisitaTecnica;
            proyecto.FechaEnvioPermiso          = input.FechaEnvioPermiso;
            proyecto.FechaAprobacionPermisos    = input.FechaAprobacionPermisos;
            proyecto.FechaEnvioPresupuesto      = input.FechaEnvioPresupuesto;
            proyecto.FechaAprobacionPresupuesto = input.FechaAprobacionPresupuesto;
            proyecto.FechaInicioActividades       = input.FechaInicioActividades;
            proyecto.FechaInicioObra              = input.FechaInicioObra;
            proyecto.FechaTentativaFin            = input.FechaTentativaFin;
            proyecto.FechaFinalizacionActividades = input.FechaFinalizacionActividades;

            // ==========================================
            // 2. CANDADOS ADMINISTRATIVOS Y PREVIOS
            // ==========================================

            if (input.FacturacionCompletada)
            {
                if (string.IsNullOrWhiteSpace(input.NumeroOC))
                    throw new GraphQLException("Bloqueo de Facturación: El proyecto no tiene un Número de OC registrado.");
                if (input.ValorFacturado <= 0)
                    throw new GraphQLException("Bloqueo Financiero: El 'Total Facturado' no puede ser 0.");
            }

            // Cierres administrativos independientes — no requieren fecha de fin de obra
            // (Solicitado por Jaime Rojas: los ítems documentales pueden cerrarse en paralelo)

            // ==========================================
            // 3. MÁQUINA DE ESTADOS AUTOMÁTICA
            // ==========================================

            // Completar los documentos ya no cierra el proyecto: el Finalizado Total es un paso aparte (punto 4.4).
            // Un proyecto cerrado sigue cerrado al guardarlo (p. ej. para registrar la OC), salvo que se reabra.
            var estabaCerrado    = estadoAnterior == "FINALIZADO_TOTAL";
            var documentosListos = DocumentosDeCierreListos(proyecto);
            var cierrePedido     = input.Cerrar.HasValue ? input.Cerrar.Value : null;
            var cerrar           = cierrePedido ?? (estabaCerrado && documentosListos);
            if (cerrar != estabaCerrado)
                ProyectoAcceso.ValidarCierreTotal(http, directorAnterior);

            if (!string.IsNullOrEmpty(input.EstadoForzado) &&
               (input.EstadoForzado == "Cancelado" || input.EstadoForzado == "Incumplimiento"))
            {
                proyecto.Estado = input.EstadoForzado;
            }
            else if (cerrar)
            {
                if (!documentosListos)
                    throw new GraphQLException("Auditoría fallida: Completa los cuatro documentos de Auditoría y Cierre antes de dar el Finalizado Total.");
                proyecto.Estado = "FINALIZADO_TOTAL";
            }
            else if (proyecto.FechaFinalizacionActividades.HasValue)
            {
                // Validación de secuencia flexible: se registra aunque no tenga inicio formal
                // (puede haberse iniciado sin autorización digital)

                var otsBorrador = await context.ProyectoOrdenesTrabajo
                    .AnyAsync(ot => ot.ProyectoId == id && ot.Estado == "Borrador" && ot.TecnicoInternoId == null);

                if (otsBorrador)
                    throw new GraphQLException("Candado Operativo: Hay Órdenes de Trabajo en estado 'Borrador'. Debes activarlas o eliminarlas antes de registrar el fin de la obra.");

                var reqPendientes = await context.ProyectoRequisiciones
                    .AnyAsync(r => r.ProyectoId == id &&
                                   r.Estado != "CERRADA" &&
                                   r.Estado != "Rechazado" && r.Estado != "Rechazada");

                if (reqPendientes)
                    throw new GraphQLException("Candado Operativo: Hay Requisiciones que no han completado su ciclo. Deben estar en estado 'CERRADA' antes de registrar el fin de obra.");

                var antPendientes = await context.ProyectoAnticipos
                    .AnyAsync(a => a.ProyectoId == id &&
                                  (a.Estado == "SOLICITADO" || a.Estado == "Por Aprobar"));

                if (antPendientes)
                    throw new GraphQLException("Candado Operativo: Hay Anticipos a contratistas pendientes de pago en WorldOffice. Ciérralos antes de registrar el fin de la obra.");

                proyecto.Estado = "FINALIZADO_PARCIAL";
            }
            else if (proyecto.FechaInicioActividades.HasValue)
            {
                // Pólizas: ya no bloquean el inicio — se registran como advertencia en el tracker
                proyecto.Estado = "EN_EJECUCIÓN";
            }
            else if (!string.IsNullOrWhiteSpace(input.CentroDeCostos) ||
                     proyecto.FechaRespuestaCliente.HasValue ||
                     proyecto.FechaAprobacionPresupuesto.HasValue ||
                     proyecto.FechaEnvioPresupuesto.HasValue ||
                     proyecto.FechaSolicitudPermisos.HasValue ||
                     !string.IsNullOrWhiteSpace(input.NumeroOC))
            {
                if (string.IsNullOrWhiteSpace(input.CentroDeCostos) &&
                    (proyecto.FechaSolicitudPermisos.HasValue || proyecto.FechaEnvioPresupuesto.HasValue))
                    throw new GraphQLException("Requisito previo: Debes registrar el Centro de Costos antes de avanzar a la fase de permisos y presupuesto.");

                proyecto.Estado = "PENDIENTE_PRELIMINARES";
            }
            else
            {
                proyecto.Estado = "PENDIENTE";
            }

            // ==========================================
            // 4. AUDITORÍA FINAL DE CALIDAD
            // ==========================================
            if (proyecto.Estado == "FINALIZADO_TOTAL")
            {
                if (string.IsNullOrWhiteSpace(input.CentroDeCostos))
                    throw new GraphQLException("Auditoría fallida: El Centro de Costos (ID WorldOffice) es obligatorio para el cierre contable del proyecto.");

                if (!input.FechaRespuestaCliente.HasValue)
                    throw new GraphQLException("Auditoría fallida: Es obligatorio registrar la 'Respuesta a Cliente (SLA)' antes de cerrar el proyecto.");

                bool tieneAlgunaFechaPermiso = input.FechaSolicitudPermisos.HasValue
                    || input.FechaVisitaTecnica.HasValue
                    || input.FechaAprobacionPermisos.HasValue;

                if (tieneAlgunaFechaPermiso &&
                    (!input.FechaSolicitudPermisos.HasValue || !input.FechaVisitaTecnica.HasValue || !input.FechaAprobacionPermisos.HasValue))
                    throw new GraphQLException("Auditoría fallida: El proyecto tiene fechas de permisos parciales. Completa la solicitud, visita técnica y aprobación — o limpia todas las fechas si no requiere permisos.");

                if (string.IsNullOrWhiteSpace(input.Polizas))
                    throw new GraphQLException("Auditoría fallida: Debes definir el Estado de Pólizas antes de cerrar.");

                var reqPendientes = await context.ProyectoRequisiciones
                    .AnyAsync(r => r.ProyectoId == id &&
                                   r.Estado != "CERRADA" &&
                                   r.Estado != "Rechazado" && r.Estado != "Rechazada");

                if (reqPendientes)
                    throw new GraphQLException("Candado Financiero: No puedes cerrar el proyecto porque hay Requisiciones que no han completado su ciclo completo.");

                var antPendientes = await context.ProyectoAnticipos
                    .AnyAsync(a => a.ProyectoId == id &&
                                  (a.Estado == "SOLICITADO" || a.Estado == "Por Aprobar"));

                if (antPendientes)
                    throw new GraphQLException("Candado Financiero: No puedes finalizar el proyecto porque hay Anticipos a contratistas esperando pago en WorldOffice.");
            }

            var actorId = ProyectoAcceso.Contexto(http).usuarioId;
            await RegistrarCambioEquipoAsync(context, proyecto.Id, actorId, "director", directorAnterior, proyecto.DirectorId);
            await RegistrarCambioEquipoAsync(context, proyecto.Id, actorId, "responsable", responsableAnterior, proyecto.ResponsableId);

            // El cierre definitivo y la reapertura quedan en la bitácora con su autor
            var quedaCerrado = proyecto.Estado == "FINALIZADO_TOTAL";
            if (quedaCerrado != estabaCerrado && actorId != Guid.Empty)
                context.ProyectoObservaciones.Add(new ProyectoObservacion
                {
                    ProyectoId    = proyecto.Id,
                    UsuarioId     = actorId,
                    Observacion   = quedaCerrado ? "Proyecto cerrado: Finalizado Total." : $"Proyecto reabierto: pasó a {EstadoLegible(proyecto.Estado)}.",
                    FechaRegistro = DateTime.UtcNow
                });
            await context.SaveChangesAsync();

            // ── Notificaciones en la campana ──────────────────────────────
            var cambioDirector    = proyecto.DirectorId != directorAnterior;
            var cambioResponsable = proyecto.ResponsableId != responsableAnterior;
            if (cambioDirector || cambioResponsable)
                await NotificarAsignacionAsync(proyecto, actorId, notificaciones, cambioDirector, cambioResponsable);
            if (proyecto.Estado != estadoAnterior)
                await notificaciones.CrearSinRepetirAsync(
                    Equipo(proyecto, actorId), TipoEstado,
                    $"El proyecto {proyecto.Codigo} — {proyecto.Nombre} pasó a {EstadoLegible(proyecto.Estado)}.",
                    proyecto.Id, TimeSpan.Zero);

            // Con los documentos completos, al director le toca dar el Finalizado Total
            if (documentosListos && !documentosAntes && !quedaCerrado && proyecto.DirectorId.HasValue && proyecto.DirectorId != actorId)
                await notificaciones.CrearSinRepetirAsync(
                    new[] { proyecto.DirectorId.Value }, TipoEstado,
                    $"El proyecto {proyecto.Codigo} — {proyecto.Nombre} tiene completos los documentos de cierre. Falta dar el Finalizado Total.",
                    proyecto.Id, TimeSpan.Zero);

            // ── Detección automática de alertas críticas ──────────────────
            await DetectarYNotificarAlertasCriticas(proyecto, context, notificaciones, actorId);

            return proyecto;
        }

        private async Task DetectarYNotificarAlertasCriticas(Proyecto proyecto, ApplicationDbContext context, NotificacionHelperService notificaciones, Guid actorId)
        {
            try
            {
                var estadosActivos = new[] { "PENDIENTE", "PENDIENTE_PRELIMINARES", "EN_EJECUCIÓN", "FINALIZADO_PARCIAL" };
                if (!estadosActivos.Contains(proyecto.Estado)) return;

                var hoy = DateTime.UtcNow.Date;
                var alertasCriticas = new List<string>();

                // 1. SLA vencido
                if (proyecto.FechaRespuestaCliente.HasValue && proyecto.FechaAsignacion != default)
                {
                    var diasSLA = (proyecto.FechaRespuestaCliente.Value.Date - proyecto.FechaAsignacion.Date).Days;
                    if (diasSLA > 1)
                        alertasCriticas.Add($"SLA vencido — {diasSLA} día(s) de retraso (Asignación: {proyecto.FechaAsignacion.Date:dd/MM/yyyy} → Respuesta cliente: {proyecto.FechaRespuestaCliente.Value.Date:dd/MM/yyyy})");
                }

                // 2. Inicio de obra sin OC
                if (proyecto.FechaInicioActividades.HasValue && string.IsNullOrWhiteSpace(proyecto.NumeroOC))
                    alertasCriticas.Add("Inicio de obra registrado sin OC del cliente");

                // 3. Fin de obra vencido
                if (proyecto.Estado == "EN_EJECUCIÓN" && proyecto.FechaFinalizacionActividades.HasValue)
                {
                    var diasVencido = (hoy - proyecto.FechaFinalizacionActividades.Value.Date).Days;
                    if (diasVencido > 0)
                        alertasCriticas.Add($"Fin de obra vencido hace {diasVencido} día(s)");
                }

                if (!alertasCriticas.Any()) return;

                // Sin correo automático (pedido por RMS, semana 53, hasta definir los KPI/SLA): llegaba uno por cada
                // guardado. Queda el aviso en la campana; el correo solo sale con "Notificar gerencia".
                var slugDivision = proyecto.LineaNegocio switch
                {
                    "civiles"            => "proyectos.civiles.alertas",
                    "energia"            => "proyectos.energia.alertas",
                    "telecomunicaciones" => "proyectos.telecom.alertas",
                    _                    => null
                };

                // Campana: gerencia, encargados de alertas de la división, el director y el responsable.
                // Se repite como máximo una vez al día mientras la alerta siga sin leer.
                var slugsAlerta = slugDivision != null
                    ? new[] { "proyectos.gerente", slugDivision }
                    : new[] { "proyectos.gerente" };
                var idsAlerta = await context.UsuarioPermisos
                    .Where(up => slugsAlerta.Contains(up.Permiso.Slug) && up.Usuario.Estado == "ACTIVO")
                    .Select(up => up.UsuarioId)
                    .Distinct()
                    .ToListAsync();
                idsAlerta.AddRange(Equipo(proyecto, actorId));
                idsAlerta.Remove(actorId); // quien guardó ya ve la alerta en pantalla

                await notificaciones.CrearSinRepetirAsync(
                    idsAlerta, TipoAlerta,
                    $"Alerta crítica en {proyecto.Codigo} — {proyecto.Nombre}: {string.Join("; ", alertasCriticas)}",
                    proyecto.Id, TimeSpan.FromHours(24));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error al detectar alertas críticas: {ex.Message}");
            }
        }

        /// <summary>Envía la alerta al flujo de n8n (correo). Devuelve true si n8n la recibió.</summary>
        private async Task<bool> NotificarAlertaCriticaN8n(
            string codigo, string nombre, string estado,
            string cliente, string responsable,
            string division, List<string> alertas, List<string> destinatarios)
        {
            try
            {
                if (!destinatarios.Any()) return false;

                using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var urlWebhook = "http://erp-n8n:5678/webhook/alerta-critica-proyecto";

                var payload = new
                {
                    codigo        = codigo,
                    nombre        = nombre,
                    estado        = estado,
                    cliente       = cliente,
                    responsable   = responsable,
                    division      = division,
                    alertas       = alertas,
                    destinatarios = destinatarios,
                    timestamp     = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + " UTC"
                };

                var json = System.Text.Json.JsonSerializer.Serialize(payload);
                var body = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
                var resp = await httpClient.PostAsync(urlWebhook, body);
                if (!resp.IsSuccessStatusCode)
                    Console.WriteLine($"n8n respondió {(int)resp.StatusCode} a la alerta crítica de {codigo} (¿flujo 'alerta-critica-proyecto' inactivo?)");
                return resp.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error al notificar alerta crítica a n8n: {ex.Message}");
                return false;
            }
        }

        // ==========================================
        // ALERTA MANUAL A GERENCIA (Panel de Alertas SLA)
        // ==========================================

        /// <summary>
        /// Envía una alerta de un proyecto a gerencia y a los responsables de alertas de la división:
        /// en la campana (con aviso push) y por correo vía n8n si el flujo está disponible.
        /// </summary>
        [Authorize(Policy = "proyectos.leer")]
        public async Task<AlertaGerenciaResultado> NotificarGerencia(
            Guid proyectoId,
            List<string>? alertas,
            [Service] ApplicationDbContext context,
            [Service] IHttpContextAccessor http,
            [Service] NotificacionHelperService notificaciones)
        {
            await ProyectoAcceso.ValidarProyectoAsync(context, http, proyectoId);
            var proyecto = await context.Proyectos.FindAsync(proyectoId)
                ?? throw new GraphQLException("Proyecto no encontrado.");

            var actorId = ProyectoAcceso.Contexto(http).usuarioId;
            var actor = await context.Usuarios.Where(u => u.Id == actorId).Select(u => u.Nombre).FirstOrDefaultAsync() ?? "Un usuario";

            var slugDivision = proyecto.LineaNegocio switch
            {
                "civiles"            => "proyectos.civiles.alertas",
                "energia"            => "proyectos.energia.alertas",
                "telecomunicaciones" => "proyectos.telecom.alertas",
                _                    => null
            };
            var slugs = slugDivision != null ? new[] { "proyectos.gerente", slugDivision } : new[] { "proyectos.gerente" };
            var destinatarios = await context.UsuarioPermisos
                .Where(up => slugs.Contains(up.Permiso.Slug) && up.Usuario.Estado == "ACTIVO")
                .Select(up => new { up.UsuarioId, up.Usuario.Email })
                .Distinct()
                .ToListAsync();

            var textos = (alertas ?? new List<string>())
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => a.Trim().Length > 200 ? a.Trim()[..200] : a.Trim())
                .Take(10)
                .ToList();
            if (textos.Count == 0) textos.Add("Revisión solicitada desde el Panel de Alertas (SLA)");

            // Campana + push (no a quien la envía)
            var ids = destinatarios.Select(d => d.UsuarioId).Where(id => id != actorId).Distinct().ToList();
            await notificaciones.CrearSinRepetirAsync(ids, TipoAlerta,
                $"{actor} envió una alerta de {proyecto.Codigo} — {proyecto.Nombre}: {string.Join("; ", textos)}",
                proyecto.Id, TimeSpan.Zero);

            // Correo vía n8n (si el flujo está activo)
            var cliente = await context.Clientes.Where(c => c.Id == proyecto.ClienteId).Select(c => c.RazonSocial).FirstOrDefaultAsync() ?? "Sin cliente";
            var responsable = proyecto.ResponsableId.HasValue
                ? await context.Usuarios.Where(u => u.Id == proyecto.ResponsableId).Select(u => u.Nombre).FirstOrDefaultAsync() ?? "Sin responsable"
                : "Sin responsable";
            var divisionLabel = EtiquetaDivision(proyecto.LineaNegocio);
            var correo = await NotificarAlertaCriticaN8n(
                proyecto.Codigo, proyecto.Nombre, proyecto.Estado, cliente, responsable, divisionLabel,
                textos.Prepend($"Alerta manual enviada por {actor}").ToList(),
                destinatarios.Select(d => d.Email).Where(e => !string.IsNullOrEmpty(e)).Distinct().ToList());

            return new AlertaGerenciaResultado(ids.Count, correo);
        }

        [Authorize(Policy = "proyectos.bitacora")]
        public async Task<ProyectoObservacion?> AddObservacion(
            ObservacionInput input,
            [Service] ApplicationDbContext context,
            [Service] IHttpContextAccessor http,
            [Service] NotificacionHelperService notificaciones)
        {
            // Seguridad: solo el director o el responsable del proyecto, o un gerente
            await ProyectoAcceso.ValidarProyectoAsync(context, http, input.ProyectoId);

            var proyecto = await context.Proyectos.FindAsync(input.ProyectoId);
            if (proyecto == null) return null;

            // El autor es siempre el usuario de la sesión (no el que envíe el cliente)
            var autorId = ProyectoAcceso.Contexto(http).usuarioId;
            if (autorId == Guid.Empty) autorId = input.UsuarioId;

            var nuevaObs = new ProyectoObservacion
            {
                ProyectoId    = input.ProyectoId,
                UsuarioId     = autorId,
                Observacion   = input.ObservacionTexto,
                FechaRegistro = DateTime.UtcNow
            };

            context.ProyectoObservaciones.Add(nuevaObs);
            await context.SaveChangesAsync();

            // Campana: avisa al director y al responsable cuando otra persona escribe en la bitácora
            var equipo = Equipo(proyecto, autorId);
            if (equipo.Length > 0)
            {
                var autor = await context.Usuarios.Where(u => u.Id == autorId).Select(u => u.Nombre).FirstOrDefaultAsync() ?? "Alguien";
                var texto = input.ObservacionTexto.Trim();
                if (texto.Length > 120) texto = texto[..117] + "...";
                await notificaciones.CrearSinRepetirAsync(
                    equipo, TipoBitacora,
                    $"{autor} escribió en la bitácora de {proyecto.Codigo} — {proyecto.Nombre}: \"{texto}\"",
                    proyecto.Id, TimeSpan.Zero);
            }

            // Recargar con el Usuario incluido — nuevaObs.Usuario nunca se asigna
            // explícitamente al crear, y sin este Include el campo puede llegar
            // nulo al frontend (mostrando "Usuario" en vez del nombre real).
            return await context.ProyectoObservaciones
                .Include(o => o.Usuario)
                .FirstOrDefaultAsync(o => o.Id == nuevaObs.Id);
        }

        // ==========================================
        // ARCHIVAR / REACTIVAR / ELIMINAR (punto 17)
        // ==========================================

        /// <summary>
        /// Archiva (anula) un proyecto sin perder su historial. Es la operación
        /// por defecto para "quitar" un proyecto de la vista activa.
        /// </summary>
        [Authorize(Policy = "proyectos.borrar")]
        public async Task<Proyecto?> ArchivarProyecto(
            Guid id,
            Guid usuarioId,
            [Service] ApplicationDbContext context,
            [Service] IHttpContextAccessor http)
        {
            // Seguridad: solo el director o el responsable del proyecto, o un gerente
            await ProyectoAcceso.ValidarProyectoAsync(context, http, id);

            var proyecto = await context.Proyectos.FindAsync(id);
            if (proyecto == null) return null;

            proyecto.Archivado = true;
            proyecto.FechaArchivado = DateTime.UtcNow;
            proyecto.ArchivadoPorId = usuarioId;

            await context.SaveChangesAsync();
            return proyecto;
        }

        /// <summary>
        /// Reactiva un proyecto previamente archivado.
        /// </summary>
        [Authorize(Policy = "proyectos.borrar")]
        public async Task<Proyecto?> ReactivarProyecto(
            Guid id,
            [Service] ApplicationDbContext context,
            [Service] IHttpContextAccessor http)
        {
            // Seguridad: solo el director o el responsable del proyecto, o un gerente
            await ProyectoAcceso.ValidarProyectoAsync(context, http, id);

            var proyecto = await context.Proyectos.FindAsync(id);
            if (proyecto == null) return null;

            proyecto.Archivado = false;
            proyecto.FechaArchivado = null;
            proyecto.ArchivadoPorId = null;

            await context.SaveChangesAsync();
            return proyecto;
        }

        /// <summary>
        /// Elimina definitivamente un proyecto. Solo permitido si no tiene
        /// ningún movimiento asociado (OTs, Requisiciones, Anticipos, Anticipos
        /// Directos, facturación o costos registrados) — para proyectos creados
        /// por error. En cualquier otro caso, se debe usar ArchivarProyecto.
        /// </summary>
        [Authorize(Policy = "proyectos.borrar")]
        public async Task<bool> EliminarProyectoDefinitivo(
            Guid id,
            [Service] ApplicationDbContext context,
            [Service] IHttpContextAccessor http)
        {
            // Seguridad: solo un gerente
            ProyectoAcceso.ValidarGerente(http);

            var proyecto = await context.Proyectos.FindAsync(id);
            if (proyecto == null) return false;

            var tieneOTs           = await context.ProyectoOrdenesTrabajo.AnyAsync(o => o.ProyectoId == id);
            var tieneRequisiciones = await context.ProyectoRequisiciones.AnyAsync(r => r.ProyectoId == id);
            var tieneAnticipos     = await context.ProyectoAnticipos.AnyAsync(a => a.ProyectoId == id);
            var tieneAnticiposDir  = await context.ProyectoAnticiposDirectos.AnyAsync(a => a.ProyectoId == id);
            var tieneCortesFacturacion = await context.ProyectoCortesFacturacion.AnyAsync(cf => cf.ProyectoId == id);
            var tieneMovimientosFinancieros =
                proyecto.ValorFacturado != 0 || proyecto.ValorGasto != 0 || proyecto.CostoRealTotal != 0;

            if (tieneOTs || tieneRequisiciones || tieneAnticipos || tieneAnticiposDir || tieneCortesFacturacion || tieneMovimientosFinancieros)
            {
                throw new GraphQLException(
                    "Este proyecto ya tiene movimientos asociados (OTs, requisiciones, anticipos o valores financieros). " +
                    "No se puede eliminar definitivamente — solo se puede archivar.");
            }

            context.Proyectos.Remove(proyecto);
            await context.SaveChangesAsync();
            return true;
        }
    }
}