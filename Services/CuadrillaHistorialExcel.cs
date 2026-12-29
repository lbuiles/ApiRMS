using System;
using System.Collections.Generic;
using System.Linq;
using ClosedXML.Excel;
using RmsErp.Api.Controllers;
using RmsErp.Api.Models.Cuadrillas;

namespace RmsErp.Api.Services
{
    /// <summary>Todo lo que tiene registrado el módulo Cuadrillas, sin filtros.</summary>
    public class CuadrillaHistorialDatos
    {
        public string GeneradoPor { get; set; } = string.Empty;
        public List<CuadrillaActividad> Actividades { get; set; } = new();
        public List<CuadrillaActividadHistorial> Cambios { get; set; } = new();
        /// <summary>Un resultado por mes calendario, calculado igual que en la pestaña KPI.</summary>
        public List<CuadrillaKpiResult> KpiPorMes { get; set; } = new();
        public List<CuadrillaDiaImproductivo> DiasMarcados { get; set; } = new();
        public List<Cuadrilla> Cuadrillas { get; set; } = new();
        public List<CuadrillaCompensatorio> Compensatorios { get; set; } = new();
        public List<CuadrillaConfigHoras> Horas { get; set; } = new();
        public List<CuadrillaFestivo> Festivos { get; set; } = new();
        public List<CuadrillaParametro> Parametros { get; set; } = new();
        /// <summary>Nombres de los usuarios que aparecen en los registros.</summary>
        public Dictionary<Guid, string> Nombres { get; set; } = new();
    }

    /// <summary>
    /// Libro de Excel con el historial completo de Cuadrillas, para conservar la información fuera del sistema.
    /// La hoja Resumen trae el número de registros de cada hoja, para compararlo con la base de datos.
    /// </summary>
    public static class CuadrillaHistorialExcel
    {
        public static XLWorkbook Construir(CuadrillaHistorialDatos d)
        {
            var wb = new XLWorkbook();
            var resumen = wb.AddWorksheet("Resumen");
            string Nombre(Guid? id) => id.HasValue && d.Nombres.TryGetValue(id.Value, out var n) ? n : string.Empty;

            CuadrillaExportController.HojaActividades(wb.AddWorksheet("Actividades"), d.Actividades, Nombre);

            var filasKpi = HojaKpiPorMes(wb.AddWorksheet("KPI por mes"), d.KpiPorMes);

            var improductivos = d.KpiPorMes.SelectMany(k => k.DiasImproductivos).OrderBy(x => x.Fecha).ThenBy(x => x.TecnicoNombre).ToList();
            Tabla(wb.AddWorksheet("Días improductivos"), new[] { "Fecha", "Técnico", "Origen", "Motivo", "Justificado" },
                improductivos.Select(x => new object?[] { x.Fecha.Date, x.TecnicoNombre, x.Origen, x.Motivo, x.Justificado ? "Sí" : "No" }));

            Tabla(wb.AddWorksheet("Días marcados a mano"), new[] { "Fecha", "Técnico", "Tipo", "Motivo", "Registrado por", "Registrado el" },
                d.DiasMarcados.OrderBy(x => x.Fecha).Select(x => new object?[]
                    { x.Fecha.Date, Nombre(x.TecnicoId), x.Tipo, x.Motivo, Nombre(x.CreadoPorId), HoraColombia(x.FechaCreacion) }), 6);

            // Compensatorios: acumulados (a mano) menos los descansos de la agenda, igual que en la pantalla
            var gastados = d.Actividades
                .Where(a => a.TipoRegistro == "Descanso" && a.EstadoPlanificacion != "Cancelada")
                .Select(a => new { a.TecnicoId, a.Fecha.Date }).Distinct()
                .GroupBy(x => x.TecnicoId).ToDictionary(g => g.Key, g => g.Count());
            var acumulados = d.Compensatorios.ToDictionary(c => c.TecnicoId, c => c.DiasAcumulados);
            var compensatorios = acumulados.Keys.Union(gastados.Keys).OrderBy(id => Nombre(id)).Select(id =>
            {
                var acum = acumulados.TryGetValue(id, out var a) ? a : 0m;
                var gast = gastados.TryGetValue(id, out var g) ? g : 0;
                return new object?[] { Nombre(id), acum, gast, acum - gast };
            }).ToList();
            Tabla(wb.AddWorksheet("Compensatorios"), new[] { "Técnico", "Días acumulados", "Días gastados", "Días pendientes" }, compensatorios);

            var porActividad = d.Actividades.ToDictionary(a => a.Id);
            Tabla(wb.AddWorksheet("Historial de cambios"),
                new[] { "Fecha del cambio", "Usuario", "Cambio", "Fecha de la actividad", "Técnico", "Actividad", "Id de la actividad" },
                d.Cambios.OrderBy(h => h.Fecha).Select(h =>
                {
                    porActividad.TryGetValue(h.ActividadId, out var a);
                    return new object?[] { HoraColombia(h.Fecha), Nombre(h.UsuarioId), h.Texto, a?.Fecha.Date, Nombre(a?.TecnicoId), a?.Actividad, h.ActividadId.ToString() };
                }), 1);

            var miembros = d.Cuadrillas.OrderBy(c => c.Nombre)
                .SelectMany(c => c.Miembros.Select(m => (Guid?)m.UsuarioId).DefaultIfEmpty(null).Select(m => new object?[]
                    { c.Nombre, CuadrillaReglas.AreaEtiqueta(c.LineaNegocio), c.Activa ? "Sí" : "No", Nombre(m) })).ToList();
            Tabla(wb.AddWorksheet("Cuadrillas y técnicos"), new[] { "Cuadrilla", "Área", "Activa", "Técnico" }, miembros);

            Tabla(wb.AddWorksheet("Base de horas"), new[] { "Técnico", "Horas semanales", "Días laborales", "Vigente desde" },
                d.Horas.OrderBy(x => x.VigenteDesde).Select(x => new object?[]
                    { x.TecnicoId.HasValue ? Nombre(x.TecnicoId) : "Todos (base general)", x.HorasSemanales, (int)x.DiasLaborales, x.VigenteDesde.Date }));
            Tabla(wb.AddWorksheet("Festivos"), new[] { "Fecha", "Festivo" },
                d.Festivos.OrderBy(x => x.Fecha).Select(x => new object?[] { x.Fecha.Date, x.Nombre }));
            Tabla(wb.AddWorksheet("Parámetros"), new[] { "Parámetro", "Valor" },
                d.Parametros.OrderBy(x => x.Clave).Select(x => new object?[] { x.Clave, x.Valor }));

            HojaResumen(resumen, d, new (string, int)[]
            {
                ("Actividades", d.Actividades.Count),
                ("KPI por mes", filasKpi),
                ("Días improductivos", improductivos.Count),
                ("Días marcados a mano", d.DiasMarcados.Count),
                ("Compensatorios", compensatorios.Count),
                ("Historial de cambios", d.Cambios.Count),
                ("Cuadrillas y técnicos", miembros.Count),
                ("Base de horas", d.Horas.Count),
                ("Festivos", d.Festivos.Count),
                ("Parámetros", d.Parametros.Count)
            });
            return wb;
        }

        private static void HojaResumen(IXLWorksheet ws, CuadrillaHistorialDatos d, (string hoja, int filas)[] hojas)
        {
            ws.Cell(1, 1).Value = "Historial completo de Cuadrillas";
            ws.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(14);
            var r = 2;
            void Dato(string t, object? v) { CuadrillaExportController.Poner(ws, r, 1, t); CuadrillaExportController.Poner(ws, r, 2, v); r++; }
            Dato("Generado el", DateTime.UtcNow.AddHours(-5).ToString("yyyy-MM-dd HH:mm") + " (hora Colombia)");
            Dato("Generado por", d.GeneradoPor);
            if (d.Actividades.Count > 0)
                Dato("Actividades desde / hasta", $"{d.Actividades.Min(a => a.Fecha):yyyy-MM-dd} / {d.Actividades.Max(a => a.Fecha):yyyy-MM-dd}");

            void Conteo(string titulo, IEnumerable<(string nombre, int n)> filas)
            {
                r++;
                CuadrillaExportController.Encabezado(ws, r++, new[] { titulo, "Registros" });
                foreach (var (nombre, n) in filas) Dato(nombre, n);
            }
            Conteo("Hoja", hojas);
            Conteo("Actividades por tipo", d.Actividades.GroupBy(a => a.TipoRegistro).OrderByDescending(g => g.Count()).Select(g => (g.Key, g.Count())));
            Conteo("Actividades por estado", d.Actividades.GroupBy(a => a.Estado).OrderByDescending(g => g.Count()).Select(g => (g.Key, g.Count())));

            r++;
            ws.Cell(r++, 1).Value = "Los KPI se calculan por mes calendario, igual que en la pestaña KPI. El mes en curso se mide hasta hoy.";
            ws.Cell(r, 1).Value = "Las cuadrillas y sus técnicos son los actuales: no se guarda quién pertenecía a cada cuadrilla en el pasado.";
            ws.Column(1).Width = 32;
            ws.Column(2).Width = 34;
        }

        private static int HojaKpiPorMes(IXLWorksheet ws, List<CuadrillaKpiResult> meses)
        {
            var filas = new List<object?[]>();
            foreach (var k in meses.OrderBy(x => x.Desde))
            {
                filas.Add(Fila(k, "TODOS", k.Global));
                filas.AddRange(k.PorTecnico.Select(t => Fila(k, t.TecnicoNombre, t.Resultado)));
            }
            Tabla(ws, new[]
            {
                "Mes", "Técnico", "Utilización %", "H. productivas", "H. disponibles",
                "Cumplimiento %", "Ejecutadas", "Programadas",
                "Visitas %", "Visitas realizadas", "Visitas programadas", "Días improductivos", "Días justificados"
            }, filas);
            for (var i = 0; i < filas.Count; i++)
                if (Equals(filas[i][1], "TODOS")) ws.Range(i + 2, 1, i + 2, 13).Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#EEF2FC"));
            return filas.Count;

            static object?[] Fila(CuadrillaKpiResult k, string tecnico, CuadrillaKpiBloque b)
            {
                CuadrillaIndicadorDto? I(string c) => b.Indicadores.FirstOrDefault(i => i.Codigo == c);
                var (u, c, v) = (I("utilizacion"), I("cumplimiento"), I("visitas"));
                return new object?[]
                {
                    k.Desde.ToString("yyyy-MM"), tecnico, u?.Valor, b.HorasProductivas, b.HorasDisponibles,
                    c?.Valor, c?.Numerador, c?.Denominador, v?.Valor, v?.Numerador, v?.Denominador,
                    b.DiasImproductivos, b.DiasJustificados
                };
            }
        }

        /// <summary>Las fechas de registro se guardan en UTC.</summary>
        internal static DateTime HoraColombia(DateTime utc) => utc.AddHours(-5);

        /// <param name="columnaConHora">Columna (desde 1) cuya fecha lleva hora; las demás fechas se muestran sin hora.</param>
        private static void Tabla(IXLWorksheet ws, string[] encabezados, IEnumerable<object?[]> filas, int columnaConHora = 0)
        {
            CuadrillaExportController.Encabezado(ws, 1, encabezados);
            var r = 2;
            foreach (var fila in filas)
            {
                for (var c = 0; c < fila.Length; c++)
                {
                    CuadrillaExportController.Poner(ws, r, c + 1, fila[c]);
                    if (fila[c] is DateTime) ws.Cell(r, c + 1).Style.DateFormat.Format = c + 1 == columnaConHora ? "yyyy-mm-dd hh:mm" : "yyyy-mm-dd";
                }
                r++;
            }
            ws.SheetView.FreezeRows(1);
            if (r > 2) ws.Range(1, 1, r - 1, encabezados.Length).SetAutoFilter();
            ws.Columns().AdjustToContents(1, Math.Min(r, 200));
            foreach (var col in ws.ColumnsUsed()) if (col.Width > 60) col.Width = 60;
        }
    }
}
