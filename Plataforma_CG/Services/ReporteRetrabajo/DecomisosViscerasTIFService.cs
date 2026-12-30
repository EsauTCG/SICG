using Dapper;
using Plataforma_CG.Models.ReporteRetrabajo;
using System.Data.SqlClient;

namespace Plataforma_CG.Services.ReporteRetrabajo
{
    public class DecomisosViscerasTIFService
    {
        private readonly string _connectionString;

        public DecomisosViscerasTIFService(
            IConfiguration configuration)
        {
            _connectionString =
                configuration.GetConnectionString("CadenaMeatTIF")
                ?? throw new InvalidOperationException(
                    "No se encontró la conexión de PyMeat.");
        }

        //=========================================
        //SACRIFICIO DIARIO
        //=========================================

        private const string SqlSacrificio = @"
SELECT
    CONVERT(DATE, B.FechaHora) AS Fecha,
    COUNT(DISTINCT A.CodigoEtiqueta) AS CantidadAnimales,
    CAST(SUM(PP.Peso) AS DECIMAL(18,3)) AS KgPie
FROM Produccion A
INNER JOIN CanalDetalle B
    ON B.ProduccionId = A.ProduccionId
INNER JOIN PesoProducto PP
    ON PP.ProduccionId = A.ProduccionId
   AND PP.TipoPesoId = 1
WHERE B.FechaHora >= @FechaInicio
  AND B.FechaHora < DATEADD(DAY, 1, @FechaFin)
GROUP BY
    CONVERT(DATE, B.FechaHora)
ORDER BY
    Fecha;";

        public async Task<IEnumerable<SacrificioDiarioTIF>>
            ConsultarSacrificioAsync(
                DateTime fechaInicio,
                DateTime fechaFin)
        {
            using var conexion =
                new SqlConnection(_connectionString);

            return await conexion.QueryAsync<SacrificioDiarioTIF>(
                SqlSacrificio,
                new
                {
                    FechaInicio = fechaInicio.Date,
                    FechaFin = fechaFin.Date
                },
                commandTimeout: 120);
        }

        //=========================================
        //DECOMISOS DE VÍSCERAS TIF
        //=========================================

        //=========================================
        // BASE DEL RASTREO DE DECOMISOS
        //=========================================

        private const string SqlBaseDecomisos = @"
;WITH Catalogo AS
(
    SELECT SKU
    FROM (VALUES
        ('DS003'), ('DS038'), ('DS009'), ('DS058'),
        ('DS101'), ('DS098'), ('DS102'), ('RD0360'),
        ('RD0090'), ('DS005'), ('DS018'), ('DS027'),
        ('DS006'), ('DS015'), ('DS025'), ('DS001'),
        ('D033'), ('D027'), ('D001'), ('D023'),
        ('D019'), ('RD0080')
    ) V(SKU)
),
PrimerosRetrabajos AS
(
    SELECT DISTINCT
        PL.SolicitudProduccionId AS PrimerRetrabajo
    FROM ProduccionLogistica PL
    INNER JOIN Produccion Entrada
        ON Entrada.ProduccionId = PL.ProduccionId
    WHERE Entrada.Articulo IN ('S013', 'S054')
),
SalidasPrimerRetrabajo AS
(
    SELECT DISTINCT
        PR.PrimerRetrabajo,
        P.ProduccionId,
        P.LoteId,
        P.CodigoEtiqueta,
        P.Articulo AS SKU,
        P.FechaProduccion,
        P.PesoNeto AS Kg
    FROM PrimerosRetrabajos PR
    INNER JOIN Produccion P
        ON P.LoteId = PR.PrimerRetrabajo
    WHERE P.Articulo = 'RD0350'
       OR EXISTS
          (
              SELECT 1
              FROM Catalogo C
              WHERE C.SKU = P.Articulo
          )
),
RamaDirecta AS
(
    SELECT
        S.PrimerRetrabajo,
        CAST(NULL AS INT) AS SegundoRetrabajo,
        S.ProduccionId,
        S.CodigoEtiqueta,

        -- Fecha oficial: solicitud de producción
        SP.FechaProduccion AS FechaProduccion,

        -- Fecha original de la etiqueta
        S.FechaProduccion AS FechaEtiqueta,

        S.SKU,
        S.Kg,
        'PRIMER RETRABAJO' AS Rama
    FROM SalidasPrimerRetrabajo S
    INNER JOIN Catalogo C
        ON C.SKU = S.SKU
    INNER JOIN SolicitudProduccion SP
        ON SP.SolicitudProduccionId = S.PrimerRetrabajo
    WHERE S.SKU <> 'RD0350'
      AND SP.FechaProduccion >= @FechaInicio
      AND SP.FechaProduccion < DATEADD(DAY, 1, @FechaFin)
),
RamaRD0350 AS
(
    SELECT
        PrimerRetrabajo,
        ProduccionId
    FROM SalidasPrimerRetrabajo
    WHERE SKU = 'RD0350'
),
SegundosRetrabajos AS
(
    SELECT DISTINCT
        R.PrimerRetrabajo,
        PL.SolicitudProduccionId AS SegundoRetrabajo
    FROM RamaRD0350 R
    INNER JOIN ProduccionLogistica PL
        ON PL.ProduccionId = R.ProduccionId
),
RamaSecundaria AS
(
    SELECT
        SR.PrimerRetrabajo,
        SR.SegundoRetrabajo,
        P.ProduccionId,
        P.CodigoEtiqueta,

        -- Fecha oficial: solicitud del segundo retrabajo
        SP.FechaProduccion AS FechaProduccion,

        -- Fecha original de la etiqueta
        P.FechaProduccion AS FechaEtiqueta,

        P.Articulo AS SKU,
        P.PesoNeto AS Kg,
        'SEGUNDO RETRABAJO' AS Rama
    FROM SegundosRetrabajos SR
    INNER JOIN Produccion P
        ON P.LoteId = SR.SegundoRetrabajo
    INNER JOIN Catalogo C
        ON C.SKU = P.Articulo
    INNER JOIN SolicitudProduccion SP
        ON SP.SolicitudProduccionId = SR.SegundoRetrabajo
    WHERE SP.FechaProduccion >= @FechaInicio
      AND SP.FechaProduccion < DATEADD(DAY, 1, @FechaFin)
),
Consolidado AS
(
    SELECT * FROM RamaDirecta
    UNION ALL
    SELECT * FROM RamaSecundaria
),
Numerado AS
(
    SELECT *,
        ROW_NUMBER() OVER
        (
            PARTITION BY ProduccionId
            ORDER BY
                CASE
                    WHEN Rama = 'PRIMER RETRABAJO' THEN 1
                    ELSE 2
                END
        ) AS RN
    FROM Consolidado
)";

        //=========================================
        // RESUMEN AGRUPADO POR FECHA Y SKU
        //=========================================

        private const string SqlDecomisos = SqlBaseDecomisos + @"
,
DecomisosDiarios AS
(
    SELECT
        CONVERT(DATE, FechaProduccion) AS Fecha,
        SKU,
        SUM(Kg) AS TotalKg
    FROM Numerado
    WHERE RN = 1
    GROUP BY
        CONVERT(DATE, FechaProduccion),
        SKU
),
SacrificioDiario AS
(
    SELECT
        CONVERT(DATE, B.FechaHora) AS Fecha,
        COUNT(DISTINCT A.CodigoEtiqueta) AS CantidadAnimales,
        SUM(PP.Peso) AS KgPie
    FROM Produccion A
    INNER JOIN CanalDetalle B
        ON B.ProduccionId = A.ProduccionId
    INNER JOIN PesoProducto PP
        ON PP.ProduccionId = A.ProduccionId
       AND PP.TipoPesoId = 1
    WHERE B.FechaHora >= @FechaInicio
      AND B.FechaHora < DATEADD(DAY, 1, @FechaFin)
    GROUP BY
        CONVERT(DATE, B.FechaHora)
)
SELECT
    D.Fecha,
    D.SKU,
    D.SKU AS Producto,
    CAST(D.TotalKg AS DECIMAL(18,3)) AS TotalKg,
    S.CantidadAnimales,
    CAST(S.KgPie AS DECIMAL(18,3)) AS KgPie,
    CAST(
        D.TotalKg * 100.0 / NULLIF(S.KgPie, 0)
        AS DECIMAL(18,4)
    ) AS Porcentaje
FROM DecomisosDiarios D
LEFT JOIN SacrificioDiario S
    ON S.Fecha = D.Fecha
ORDER BY
    D.Fecha,
    D.SKU;";

        //=========================================
        // DETALLE INDIVIDUAL DE ETIQUETAS
        //=========================================

        private const string SqlDetalleDecomisos = SqlBaseDecomisos + @"
SELECT
    CONVERT(DATE, FechaProduccion) AS Fecha,
    SKU,
    ProduccionId,
    CodigoEtiqueta,
    CAST(Kg AS DECIMAL(18,3)) AS Kg,
    Rama
FROM Numerado
WHERE RN = 1
  AND SKU = @SKU
ORDER BY
    FechaProduccion,
    CodigoEtiqueta;";

        //=========================================
        // MÉTODOS DE CONSULTA
        //=========================================

        public async Task<IEnumerable<ResumenDecomisosTIF>>
            ConsultarDecomisosAsync(
                DateTime fechaInicio,
                DateTime fechaFin)
        {
            using var conexion = new SqlConnection(_connectionString);

            return await conexion.QueryAsync<ResumenDecomisosTIF>(
                SqlDecomisos,
                new
                {
                    FechaInicio = fechaInicio.Date,
                    FechaFin = fechaFin.Date
                },
                commandTimeout: 120);
        }

        public async Task<IEnumerable<DetalleDecomisoTIF>>
            ConsultarDetalleDecomisosAsync(
                DateTime fechaInicio,
                DateTime fechaFin,
                string sku)
        {
            using var conexion = new SqlConnection(_connectionString);

            return await conexion.QueryAsync<DetalleDecomisoTIF>(
                SqlDetalleDecomisos,
                new
                {
                    FechaInicio = fechaInicio.Date,
                    FechaFin = fechaFin.Date,
                    SKU = sku
                },
                commandTimeout: 120);
        }

    }
}
