using System;
using System.Collections.Generic;
using System.Linq;

namespace Plataforma_CG.Models
{
    public class ReporteCumplimientoCalidadViewModel
    {
        public string Periodo { get; set; } = "dia";
        public string PeriodoNombre { get; set; } = "Diario";
        public DateTime FechaReferencia { get; set; }
        public DateTime FechaInicio { get; set; }
        public DateTime FechaFin { get; set; }
        public string Error { get; set; }
        public List<ReporteCumplimientoCalidadDiaViewModel> Dias { get; set; } = new List<ReporteCumplimientoCalidadDiaViewModel>();
        public int[] CanalesConHallazgosPorCuadrante => Enumerable.Range(0, 6)
            .Select(i => Dias.Sum(d => i < d.CanalesConHallazgosPorCuadrante.Length ? d.CanalesConHallazgosPorCuadrante[i] : 0))
            .ToArray();

        public int TotalCanales => Dias.Sum(d => d.TotalCanales);
        public int Conformes => Dias.Sum(d => d.Conformes);
        public int NoConformes => Dias.Sum(d => d.NoConformes);
        public int Auditadas => Dias.Sum(d => d.Auditadas);
        public int ConHallazgos => Dias.Sum(d => d.ConHallazgos);
        public int MateriaFecal => Dias.Sum(d => d.MateriaFecal);
        public int Alimento => Dias.Sum(d => d.Alimento);
        public int Leche => Dias.Sum(d => d.Leche);
        public int OtrosHallazgos => Dias.Sum(d => d.OtrosHallazgos);
        public double PorcentajeCumplimiento => TotalCanales > 0 ? Conformes * 100.0 / TotalCanales : 0;
        public double PorcentajeHallazgos => TotalCanales > 0 ? ConHallazgos * 100.0 / TotalCanales : 0;
        public double PorcentajeMateriaFecal => TotalCanales > 0 ? MateriaFecal * 100.0 / TotalCanales : 0;
        public double PorcentajeAlimento => TotalCanales > 0 ? Alimento * 100.0 / TotalCanales : 0;
        public double PorcentajeLeche => TotalCanales > 0 ? Leche * 100.0 / TotalCanales : 0;
        public double PorcentajeOtrosHallazgos => TotalCanales > 0 ? OtrosHallazgos * 100.0 / TotalCanales : 0;
    }

    public class ReporteCumplimientoCalidadDiaViewModel
    {
        public DateTime Fecha { get; set; }
        public int TotalCanales { get; set; }
        public int Conformes { get; set; }
        public int NoConformes { get; set; }
        public int Auditadas { get; set; }
        public int ConHallazgos { get; set; }
        public int MateriaFecal { get; set; }
        public int Alimento { get; set; }
        public int Leche { get; set; }
        public int OtrosHallazgos { get; set; }
        public int[] CanalesConHallazgosPorCuadrante { get; set; } = new int[6];
        public double PorcentajeCumplimiento => TotalCanales > 0 ? Conformes * 100.0 / TotalCanales : 0;
        public double PorcentajeHallazgos => TotalCanales > 0 ? ConHallazgos * 100.0 / TotalCanales : 0;
    }
}
