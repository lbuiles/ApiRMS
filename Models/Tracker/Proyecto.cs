using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using RmsErp.Api.Models.Usuarios;

namespace RmsErp.Api.Models.Tracker
{
    [Table("Proyectos")]
    public class Proyecto
    {
        [Key]
        public Guid Id { get; set; } = Guid.NewGuid();

        public string LineaNegocio { get; set; } = string.Empty;

        [Required]
        public string Codigo { get; set; } = string.Empty;

        [Required]
        public string Nombre { get; set; } = string.Empty;

        [Required]
        public Guid ClienteId { get; set; }
        
        // --- Nuevos campos de creación ---
        public string? SupervisorCliente { get; set; }
        public DateTime? FechaRespuestaCliente { get; set; } // Para calcular SLA 24h

        /// <summary>Director de Proyectos a cargo. Se mantiene aunque cambie el responsable.</summary>
        public Guid? DirectorId { get; set; }

        /// <summary>Quien gestiona el proyecto en el día a día (coordinador, supervisor o asistente).</summary>
        public Guid? ResponsableId { get; set; }

        public string Estado { get; set; } = "Pendiente";

        // --- Fechas del Workflow ---
        public DateTime FechaAsignacion { get; set; } = DateTime.UtcNow;
        public DateTime? FechaSolicitudPermisos { get; set; }
        public DateTime? FechaVisitaTecnica { get; set; }
        public DateTime? FechaEnvioPermiso { get; set; } // Para calcular SLA 48h
        public DateTime? FechaAprobacionPermisos { get; set; }
        public DateTime? FechaEnvioPresupuesto { get; set; }
        public DateTime? FechaAprobacionPresupuesto { get; set; }
        public DateTime? FechaInicioActividades { get; set; }    // Autorización de inicio (gestión)
        public DateTime? FechaInicioObra { get; set; }           // Inicio físico real en sitio
        public DateTime? FechaTentativaFin { get; set; }         // Compromiso del colaborador
        public DateTime? FechaFinalizacionActividades { get; set; }

        // --- Datos Administrativos / Terceros ---
        public string? Contratista { get; set; }

        // Ejecutor de obra (técnico interno de campo) — distinto del Responsable (gerente/director)
        public Guid? EjecutorInternoId { get; set; }
        public string? Polizas { get; set; } // Ej: "Requiere", "No Requiere"
        public string? CentroDeCostos { get; set; }

        // --- Cierre Administrativo (Checklists) ---
        public bool DossierEntregado { get; set; } = false;
        public bool LiquidacionTerminada { get; set; } = false;
        public bool FacturacionCompletada { get; set; } = false;
        public bool CierreTecnicoAprobado { get; set; } = false;

        // --- Financiero ---
        public string? NumeroOC { get; set; }
        [Column(TypeName = "decimal(18,2)")]
        public decimal ValorOC { get; set; } = 0;
        
        [Column(TypeName = "decimal(18,2)")]
        public decimal ValorGasto { get; set; } = 0;
        
        [Column(TypeName = "decimal(18,2)")]
        public decimal ValorFacturado { get; set; } = 0;

        [Column(TypeName = "decimal(18,2)")]
        public decimal CostoRealTotal { get; set; } = 0;

        // --- Propiedades Calculadas ---
        [NotMapped]
        // Punto 13 (semana 38/39): la utilidad debe descontar TAMBIEN los
        // Costos de OTs (CostoRealTotal), no solo los Gastos REQ (ValorGasto).
        // Antes esta fórmula no incluía CostoRealTotal, por lo que el Panel de
        // Control (Dashboard) mostraba una utilidad distinta (más alta) que la
        // que se ve correctamente calculada dentro de cada proyecto (Control PO).
        public decimal Utilidad => ValorFacturado - ValorGasto - CostoRealTotal;
        
        [NotMapped]
        public decimal PorcentajeAvanceFinanciero => ValorOC > 0 ? (ValorFacturado / ValorOC) * 100 : 0;

        // --- Archivado / Eliminación lógica ---
        public bool Archivado { get; set; } = false;
        public DateTime? FechaArchivado { get; set; }
        public Guid? ArchivadoPorId { get; set; }

        [ForeignKey("ArchivadoPorId")]
        public Usuario? ArchivadoPor { get; set; }

        // --- Relaciones de Navegación ---
        [ForeignKey("ClienteId")]
        public Clientes.Cliente? Cliente { get; set; }

        [ForeignKey("DirectorId")]
        public Usuario? Director { get; set; }

        [ForeignKey("ResponsableId")]
        public Usuario? Responsable { get; set; }

        [ForeignKey("EjecutorInternoId")]
        public Usuario? EjecutorInterno { get; set; }

        public List<ProyectoObservacion> Observaciones { get; set; } = new List<ProyectoObservacion>();
        public List<ProyectoRequisicion> Requisiciones { get; set; } = new List<ProyectoRequisicion>();
        public List<ProyectoOrdenTrabajo> OrdenesTrabajo { get; set; } = new List<ProyectoOrdenTrabajo>();
        public List<ProyectoAnticipo> Anticipos { get; set; } = new List<ProyectoAnticipo>();
        public List<ProyectoAnticipoDirecto> AnticiposDirectos { get; set; } = new List<ProyectoAnticipoDirecto>();
        public List<ProyectoCorteFacturacion> CortesFacturacion { get; set; } = new List<ProyectoCorteFacturacion>();
    }
}