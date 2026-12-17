using Plataforma_CG.Models.Operaciones.Pieles;
using System.Data;
using System.Data.SqlClient;

namespace Plataforma_CG.AccesoDatos.Operaciones.Pieles
{
    public partial class AccesoPieles
    {
        public List<PielesModel> ConsultarPielesPorLote(long loteId, string productoCodigo)
        {
            var lista = new List<PielesModel>();
            const string query = @"SELECT b.LoteId, b.Nombre AS Lote, a.ProduccionId,
       a.CodigoEtiqueta, a.PesoNeto, a.FechaProduccion
FROM Produccion a
INNER JOIN Lote b ON b.LoteId = a.LoteId
WHERE a.LoteId = @LoteId
  AND a.Estatus = 1
  AND a.CodigoEtiqueta LIKE '%PIET%'
  AND a.Articulo = @ProductoCodigo
ORDER BY a.FechaProduccion;";

            using (var connection = new SqlConnection(_cadenatif))
            using (var command = new SqlCommand(query, connection))
            {
                command.Parameters.Add("@LoteId", SqlDbType.BigInt).Value = loteId;
                command.Parameters.Add("@ProductoCodigo", SqlDbType.VarChar, 20).Value = productoCodigo;
                connection.Open();

                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        lista.Add(new PielesModel
                        {
                            LoteId = Convert.ToInt64(reader["LoteId"]),
                            Lote = Convert.ToString(reader["Lote"]),
                            ProduccionId = Convert.ToInt64(reader["ProduccionId"]),
                            CodigoEtiqueta = Convert.ToString(reader["CodigoEtiqueta"]),
                            PesoNeto = Convert.ToDouble(reader["PesoNeto"]),
                            FechaProduccion = Convert.ToString(reader["FechaProduccion"])
                        });
                    }
                }
            }

            var reservadas = new HashSet<long>();
            const string queryReservadas = @"SELECT d.ProduccionId
FROM dbo.PreasignacionPielesDetalle d
INNER JOIN dbo.PreasignacionPieles p ON p.PreasignacionId = d.PreasignacionId
WHERE d.EstadoDetalle = 'RESERVADA' AND p.Estado = 'BORRADOR';";
            using (var connection = new SqlConnection(_cadena))
            using (var command = new SqlCommand(queryReservadas, connection))
            {
                connection.Open();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                        reservadas.Add(Convert.ToInt64(reader["ProduccionId"]));
                }
            }

            lista.RemoveAll(piel => reservadas.Contains(piel.ProduccionId));
            return lista;
        }

        public bool ActualizarPrecio(int pedidoId, int preasignacionId, string usuario,
            string productoCodigo, decimal precio, decimal peso)
        {
            const string query = @"UPDATE op
SET op.Precio = @Precio, op.Peso = @Peso
FROM OrdenVentaProducto op
INNER JOIN dbo.PreasignacionPieles p ON p.OrdenVentaId = op.PedidoId
WHERE op.PedidoId = @PedidoId
  AND op.ProductoCodigo = @ProductoCodigo
  AND p.PreasignacionId = @PreasignacionId
  AND p.Usuario = @Usuario
  AND p.Estado = 'BORRADOR';";

            using (var connection = new SqlConnection(_cadena))
            using (var command = new SqlCommand(query, connection))
            {
                command.Parameters.Add("@PedidoId", SqlDbType.Int).Value = pedidoId;
                command.Parameters.Add("@PreasignacionId", SqlDbType.Int).Value = preasignacionId;
                command.Parameters.Add("@Usuario", SqlDbType.NVarChar, 256).Value = usuario;
                command.Parameters.Add("@ProductoCodigo", SqlDbType.VarChar, 20).Value = productoCodigo;
                command.Parameters.Add("@Precio", SqlDbType.Decimal).Value = precio;
                command.Parameters.Add("@Peso", SqlDbType.Decimal).Value = peso;
                connection.Open();
                return command.ExecuteNonQuery() > 0;
            }
        }

        public bool CompletarPreasignacion(int preasignacionId, int ordenVentaId, string usuario)
        {
            using (var connection = new SqlConnection(_cadena))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction())
                {
                    try
                    {
                        const string updateDetails = @"UPDATE dbo.PreasignacionPielesDetalle
SET EstadoDetalle = 'SURTIDA', FechaLiberacion = SYSDATETIME()
WHERE PreasignacionId = @PreasignacionId AND EstadoDetalle = 'RESERVADA';";
                        using (var command = new SqlCommand(updateDetails, connection, transaction))
                        {
                            command.Parameters.Add("@PreasignacionId", SqlDbType.Int).Value = preasignacionId;
                            if (command.ExecuteNonQuery() == 0)
                            {
                                transaction.Rollback();
                                return false;
                            }
                        }

                        const string updateHeader = @"UPDATE dbo.PreasignacionPieles
SET Estado = 'SURTIDA', FechaModificacion = SYSDATETIME()
WHERE PreasignacionId = @PreasignacionId
  AND OrdenVentaId = @OrdenVentaId
  AND Usuario = @Usuario
  AND Estado = 'BORRADOR';";
                        using (var command = new SqlCommand(updateHeader, connection, transaction))
                        {
                            command.Parameters.Add("@PreasignacionId", SqlDbType.Int).Value = preasignacionId;
                            command.Parameters.Add("@OrdenVentaId", SqlDbType.Int).Value = ordenVentaId;
                            command.Parameters.Add("@Usuario", SqlDbType.NVarChar, 256).Value = usuario;
                            if (command.ExecuteNonQuery() != 1)
                            {
                                transaction.Rollback();
                                return false;
                            }
                        }

                        transaction.Commit();
                        return true;
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw;
                    }
                }
            }
        }

        #region Pieles2
        public List<OrdenVentaPielesModel> ConsultarOrdenesVentaPieles(string productoCodigo)
        {
            var lista = new List<OrdenVentaPielesModel>();

            string query = @"
        SELECT
            a.Id,
            a.Consecutivo,
            a.Serie,
            a.FechaEntrega,
            a.Cliente,
            c.Nombrecliente AS NombreCliente,
            a.Vendedor,
            a.Ruta,
            a.Presentacion,
            a.Observacion,
            SUM(b.Cajas) AS Cajas
        FROM OrdenVenta a
        INNER JOIN OrdenVentaProducto b
            ON b.PedidoId = a.Id
        INNER JOIN ClienteSap c
            ON c.Cliente = a.Cliente
LEFT JOIN PreasignacionPieles p
    ON p.OrdenVentaId = a.Id
   AND p.Estado <> 'CANCELADA'
        WHERE b.ProductoCodigo= @ProductoCodigo AND p.OrdenVentaId IS NULL
        GROUP BY
            a.Id,
            a.Consecutivo,
            a.Serie,
            a.FechaEntrega,
            a.Cliente,
            c.Nombrecliente,
            a.Vendedor,
            a.Ruta,
            a.Presentacion,
            a.Observacion
        ORDER BY
            a.FechaEntrega,
            a.Consecutivo;
    ";
            
            using (SqlConnection conn = new SqlConnection(_cadena))
            using (SqlCommand cmd = new SqlCommand(query, conn))
            {
                conn.Open();

                cmd.Parameters.Add("@ProductoCodigo", SqlDbType.VarChar, 20)
    .Value = productoCodigo;

                using (SqlDataReader dr = cmd.ExecuteReader())
                {
                    while (dr.Read())
                    {
                        lista.Add(new OrdenVentaPielesModel
                        {
                            Id = Convert.ToInt32(dr["Id"]),

                            Consecutivo = dr["Consecutivo"] == DBNull.Value
                                ? null
                                : Convert.ToString(dr["Consecutivo"]),

                            Serie = dr["Serie"] == DBNull.Value
                                ? null
                                : Convert.ToString(dr["Serie"]),

                            FechaEntrega = dr["FechaEntrega"] == DBNull.Value
                                ? (DateTime?)null
                                : Convert.ToDateTime(dr["FechaEntrega"]),

                            Cliente = dr["Cliente"] == DBNull.Value
                                ? null
                                : Convert.ToString(dr["Cliente"]),

                            NombreCliente = dr["NombreCliente"] == DBNull.Value
                                ? null
                                : Convert.ToString(dr["NombreCliente"]),

                            Vendedor = dr["Vendedor"] == DBNull.Value
                                ? null
                                : Convert.ToString(dr["Vendedor"]),

                            Ruta = dr["Ruta"] == DBNull.Value
                                ? null
                                : Convert.ToString(dr["Ruta"]),

                            Presentacion = dr["Presentacion"] == DBNull.Value
                                ? null
                                : Convert.ToString(dr["Presentacion"]),

                            Observacion = dr["Observacion"] == DBNull.Value
                                ? null
                                : Convert.ToString(dr["Observacion"]),

                            Cajas = dr["Cajas"] == DBNull.Value
                                ? 0m
                                : Convert.ToDecimal(dr["Cajas"])
                        });
                    }
                }
            }

            return lista;
        }

        // Consulta una orden específica, incluso si ya tiene preasignación.
        public OrdenVentaPielesModel ConsultarOrdenVentaPorId(long ordenVentaId)
        {
            if (ordenVentaId <= 0)
                return null;

            OrdenVentaPielesModel orden = null;

            string query = @"
        SELECT
            a.Id,
            a.Consecutivo,
            a.Serie,
            a.FechaEntrega,
            a.Cliente,
            c.Nombrecliente AS NombreCliente,
            a.Vendedor,
            a.Ruta,
            a.Presentacion,
            a.Observacion,
            SUM(b.Cajas) AS Cajas
        FROM OrdenVenta a
        INNER JOIN OrdenVentaProducto b
            ON b.PedidoId = a.Id
        INNER JOIN ClienteSap c
            ON c.Cliente = a.Cliente
        WHERE
            a.Id = @OrdenVentaId
            AND b.ProductoCodigo IN ('RD021', 'RD023')
        GROUP BY
            a.Id,
            a.Consecutivo,
            a.Serie,
            a.FechaEntrega,
            a.Cliente,
            c.Nombrecliente,
            a.Vendedor,
            a.Ruta,
            a.Presentacion,
            a.Observacion;";

            using (SqlConnection conn = new SqlConnection(_cadena))
            using (SqlCommand cmd = new SqlCommand(query, conn))
            {
                cmd.Parameters.Add("@OrdenVentaId", SqlDbType.BigInt).Value = ordenVentaId;

                conn.Open();

                using (SqlDataReader dr = cmd.ExecuteReader())
                {
                    if (dr.Read())
                    {
                        int ordId = dr.GetOrdinal("Id");
                        int ordConsecutivo = dr.GetOrdinal("Consecutivo");
                        int ordSerie = dr.GetOrdinal("Serie");
                        int ordFechaEntrega = dr.GetOrdinal("FechaEntrega");
                        int ordCliente = dr.GetOrdinal("Cliente");
                        int ordNombreCliente = dr.GetOrdinal("NombreCliente");
                        int ordVendedor = dr.GetOrdinal("Vendedor");
                        int ordRuta = dr.GetOrdinal("Ruta");
                        int ordPresentacion = dr.GetOrdinal("Presentacion");
                        int ordObservacion = dr.GetOrdinal("Observacion");
                        int ordCajas = dr.GetOrdinal("Cajas");

                        orden = new OrdenVentaPielesModel
                        {
                            Id = Convert.ToInt32(dr.GetValue(ordId)),
                            Consecutivo = dr.IsDBNull(ordConsecutivo) ? null : dr.GetString(ordConsecutivo),
                            Serie = dr.IsDBNull(ordSerie) ? null : dr.GetString(ordSerie),
                            FechaEntrega = dr.IsDBNull(ordFechaEntrega) ? (DateTime?)null : dr.GetDateTime(ordFechaEntrega),
                            Cliente = dr.IsDBNull(ordCliente) ? null : dr.GetString(ordCliente),
                            NombreCliente = dr.IsDBNull(ordNombreCliente) ? null : dr.GetString(ordNombreCliente),
                            Vendedor = dr.IsDBNull(ordVendedor) ? null : dr.GetString(ordVendedor),
                            Ruta = dr.IsDBNull(ordRuta) ? null : dr.GetString(ordRuta),
                            Presentacion = dr.IsDBNull(ordPresentacion) ? null : dr.GetString(ordPresentacion),
                            Observacion = dr.IsDBNull(ordObservacion) ? null : dr.GetString(ordObservacion),
                            Cajas = dr.IsDBNull(ordCajas) ? 0m : Convert.ToDecimal(dr.GetValue(ordCajas))
                        };
                    }
                }
            }

            return orden;
        }

        #endregion
        public async Task<int> GuardarAsync(PreasignacionPielesModel model)
        {

            using (SqlConnection cn = new SqlConnection(_cadena))
            {
                await cn.OpenAsync();

                using (SqlTransaction transaction = cn.BeginTransaction())
                {
                    try
                    {
                        int preasignacionId;

                        // Buscar una preasignación en borrador para esa orden y usuario.
                        string sqlCabecera = @"
                        SELECT PreasignacionId
                        FROM dbo.PreasignacionPieles WITH (UPDLOCK, HOLDLOCK)
                        WHERE OrdenVentaId = @OrdenVentaId
                          AND Usuario = @Usuario
                          AND Estado = 'BORRADOR';";

                        using (SqlCommand cmd = new SqlCommand(
                            sqlCabecera, cn, transaction))
                        {
                            cmd.Parameters.Add("@OrdenVentaId", SqlDbType.Int)
                                .Value = model.OrdenVentaId;

                            cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 256)
                                .Value = model.Usuario;

                            object resultado = await cmd.ExecuteScalarAsync();

                            if (resultado != null)
                            {
                                preasignacionId = Convert.ToInt32(resultado);

                                string sqlActualizar = @"
                                UPDATE dbo.PreasignacionPieles
                                SET FechaModificacion = SYSDATETIME()
                                WHERE PreasignacionId = @PreasignacionId;";

                                using (SqlCommand update = new SqlCommand(
                                    sqlActualizar, cn, transaction))
                                {
                                    update.Parameters.Add("@PreasignacionId", SqlDbType.Int)
                                        .Value = preasignacionId;

                                    await update.ExecuteNonQueryAsync();
                                }

                                // Reemplazar los detalles anteriores.
                                string sqlEliminar = @"
                                DELETE FROM dbo.PreasignacionPielesDetalle
                                WHERE PreasignacionId = @PreasignacionId;";

                                using (SqlCommand delete = new SqlCommand(
                                    sqlEliminar, cn, transaction))
                                {
                                    delete.Parameters.Add("@PreasignacionId", SqlDbType.Int)
                                        .Value = preasignacionId;

                                    await delete.ExecuteNonQueryAsync();
                                }
                            }
                            else
                            {
                                string sqlInsertar = @"
                                INSERT INTO dbo.PreasignacionPieles
                                (
                                    OrdenVentaId,
                                    Usuario
                                )
                                OUTPUT INSERTED.PreasignacionId
                                VALUES
                                (
                                    @OrdenVentaId,
                                    @Usuario
                                );";

                                using (SqlCommand insert = new SqlCommand(
                                    sqlInsertar, cn, transaction))
                                {
                                    insert.Parameters.Add("@OrdenVentaId", SqlDbType.Int)
                                        .Value = model.OrdenVentaId;

                                    insert.Parameters.Add("@Usuario", SqlDbType.NVarChar, 256)
                                        .Value = model.Usuario;

                                    preasignacionId = Convert.ToInt32(
                                        await insert.ExecuteScalarAsync());
                                }
                            }
                        }

                        // Insertar los detalles recibidos.
                        string sqlDetalle = @"
                        INSERT INTO dbo.PreasignacionPielesDetalle
                        (
                            PreasignacionId,
                            LoteId,
                            ProduccionId,
                            CodigoEtiqueta,
                            PesoNeto
                        )
                        VALUES
                        (
                            @PreasignacionId,
                            @LoteId,
                            @ProduccionId,
                            @CodigoEtiqueta,
                            @PesoNeto
                        );";

                        foreach (var piel in model.Pieles ?? new List<PreasignacionPielesDetalleModel>())
                        {
                            using (SqlCommand cmdDetalle = new SqlCommand(
                                sqlDetalle, cn, transaction))
                            {
                                cmdDetalle.Parameters.Add("@PreasignacionId", SqlDbType.Int)
                                    .Value = preasignacionId;

                            cmdDetalle.Parameters.Add("@LoteId", SqlDbType.BigInt)
                                    .Value = piel.LoteId;

                            cmdDetalle.Parameters.Add("@ProduccionId", SqlDbType.BigInt)
                                    .Value = piel.ProduccionId;

                                cmdDetalle.Parameters.Add("@CodigoEtiqueta", SqlDbType.NVarChar, 100)
                                    .Value = piel.CodigoEtiqueta ?? "";

                                SqlParameter peso = cmdDetalle.Parameters.Add(
                                    "@PesoNeto", SqlDbType.Decimal);

                                peso.Precision = 18;
                                peso.Scale = 3;
                                peso.Value = piel.PesoNeto;

                                await cmdDetalle.ExecuteNonQueryAsync();
                            }
                        }

                        transaction.Commit();

                        return preasignacionId;
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw;
                    }
                }
            }
        }
        public async Task<PreasignacionPielesModel> ConsultarAsync(
            int ordenVentaId, string usuario)
        {
            PreasignacionPielesModel model = null;

            using (SqlConnection cn = new SqlConnection(_cadena))
            {
                await cn.OpenAsync();

                string sqlCabecera = @"
            SELECT
                PreasignacionId,
                OrdenVentaId,
                Usuario,
                Estado,
                FechaCreacion,
                FechaModificacion
            FROM dbo.PreasignacionPieles
            WHERE OrdenVentaId = @OrdenVentaId
              AND Usuario = @Usuario
              AND Estado = 'BORRADOR';";

                using (SqlCommand cmd = new SqlCommand(sqlCabecera, cn))
                {
                    cmd.Parameters.Add("@OrdenVentaId", SqlDbType.Int)
                        .Value = ordenVentaId;

                    cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 256)
                        .Value = usuario;

                    using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                    {
                        if (await reader.ReadAsync())
                        {
                            model = new PreasignacionPielesModel
                            {
                                PreasignacionId =
                                    Convert.ToInt32(reader["PreasignacionId"]),

                                OrdenVentaId =
                                    Convert.ToInt32(reader["OrdenVentaId"]),

                                Usuario = reader["Usuario"].ToString(),
                                Estado = reader["Estado"].ToString(),

                                FechaCreacion =
                                    Convert.ToDateTime(reader["FechaCreacion"]),

                                FechaModificacion =
                                    Convert.ToDateTime(reader["FechaModificacion"])
                            };
                        }
                    }
                }

                if (model == null)
                    return null;

                string sqlDetalle = @"
            SELECT
                PreasignacionDetalleId,
                PreasignacionId,
                LoteId,
                ProduccionId,
                CodigoEtiqueta,
                PesoNeto
            FROM dbo.PreasignacionPielesDetalle
            WHERE PreasignacionId = @PreasignacionId
              AND EstadoDetalle = 'RESERVADA'
            ORDER BY PreasignacionDetalleId;";

                using (SqlCommand cmd = new SqlCommand(sqlDetalle, cn))
                {
                    cmd.Parameters.Add("@PreasignacionId", SqlDbType.Int)
                        .Value = model.PreasignacionId;

                    using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            model.Pieles.Add(new PreasignacionPielesDetalleModel
                            {
                                PreasignacionDetalleId =
                                    Convert.ToInt32(reader["PreasignacionDetalleId"]),

                                PreasignacionId =
                                    Convert.ToInt32(reader["PreasignacionId"]),

                                LoteId = Convert.ToInt64(reader["LoteId"]),

                                ProduccionId =
                                    Convert.ToInt64(reader["ProduccionId"]),

                                CodigoEtiqueta =
                                    reader["CodigoEtiqueta"].ToString(),

                                PesoNeto = Convert.ToDecimal(reader["PesoNeto"])
                            });
                        }
                    }
                }
            }

            return model;
        }
        public async Task<List<PreasignacionPielesModel>> ConsultarPreviasAsync(
            string usuario)
        {
            var lista = new List<PreasignacionPielesModel>();

            using (SqlConnection cn = new SqlConnection(_cadena))
            {
                await cn.OpenAsync();

                string sql = @"
            SELECT
                PreasignacionId,
                OrdenVentaId,
                Usuario,
                Estado,
                FechaCreacion,
                FechaModificacion
            FROM dbo.PreasignacionPieles
            WHERE Estado = 'BORRADOR'
            ORDER BY FechaModificacion DESC;";

                using (SqlCommand cmd = new SqlCommand(sql, cn))
                {
                    using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            lista.Add(new PreasignacionPielesModel
                            {
                                PreasignacionId =
                                    Convert.ToInt32(reader["PreasignacionId"]),

                                OrdenVentaId =
                                    Convert.ToInt32(reader["OrdenVentaId"]),

                                Usuario = reader["Usuario"].ToString(),
                                Estado = reader["Estado"].ToString(),

                                FechaCreacion =
                                    Convert.ToDateTime(reader["FechaCreacion"]),

                                FechaModificacion =
                                    Convert.ToDateTime(reader["FechaModificacion"])
                            });
                        }
                    }
                }
            }

            return lista;
        }
        public async Task<dynamic> ContarPesoOrd(long id)
        {
            using (SqlConnection cn = new SqlConnection(_cadena))
            {
                await cn.OpenAsync();

                string sql = @"
            SELECT
                ISNULL(MAX(b.Precio), 0) AS Precio,
                ISNULL(SUM(b.Peso), 0) AS Peso
            FROM OrdenVenta a
            INNER JOIN OrdenVentaProducto b
                ON b.PedidoId = a.Id
            INNER JOIN ClienteSap c
                ON c.Cliente = a.Cliente
            WHERE a.Id = @Id;";

                using (SqlCommand cmd = new SqlCommand(sql, cn))
                {
                    cmd.Parameters.Add("@Id", SqlDbType.Int).Value = Convert.ToInt32(id);

                    using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                    {
                        if (await reader.ReadAsync())
                        {
                            return new
                            {
                                Precio = Convert.ToDecimal(reader["Precio"]),
                                Peso = Convert.ToDecimal(reader["Peso"])
                            };
                        }
                    }
                }
            }

            return new
            {
                Precio = 0m,
                Peso = 0m
            };
        }
        public async Task<double> ContarPesoPreasig(long id)
        {
            double res = 0;

            using (SqlConnection cn = new SqlConnection(_cadena))
            {
                await cn.OpenAsync();

                string sql = @"
            SELECT
                ISNULL(SUM(b.PesoNeto), 0) AS Peso
            FROM dbo.PreasignacionPieles a
            INNER JOIN dbo.PreasignacionPielesDetalle b
                ON b.PreasignacionId = a.PreasignacionId
            WHERE a.OrdenVentaId = @Id
              AND a.Estado = 'BORRADOR'
              AND b.EstadoDetalle = 'RESERVADA';";

                using (SqlCommand cmd = new SqlCommand(sql, cn))
                {
                    cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;

                    object resultado = await cmd.ExecuteScalarAsync();

                    if (resultado != null && resultado != DBNull.Value)
                        res = Convert.ToDouble(resultado);
                }
            }

            return res;
        }
        public async Task<bool> EliminarPielAsync(
            int preasignacionId,
            long produccionId,
            string usuario)
        {
            using (SqlConnection cn = new SqlConnection(_cadena))
            {
                await cn.OpenAsync();

                using (SqlTransaction transaction = cn.BeginTransaction())
                {
                    try
                    {
                        string sql = @"
                    UPDATE d
                    SET
                        d.EstadoDetalle = 'LIBERADA',
                        d.FechaLiberacion = SYSDATETIME()
                    FROM dbo.PreasignacionPielesDetalle d
                    INNER JOIN dbo.PreasignacionPieles p
                        ON p.PreasignacionId = d.PreasignacionId
                    WHERE d.PreasignacionId = @PreasignacionId
                      AND d.ProduccionId = @ProduccionId
                      AND d.EstadoDetalle = 'RESERVADA'
                      AND p.Estado = 'BORRADOR'
                      AND p.Usuario = @Usuario;";

                        using (SqlCommand cmd = new SqlCommand(
                            sql, cn, transaction))
                        {
                            cmd.Parameters.Add("@PreasignacionId", SqlDbType.Int)
                                .Value = preasignacionId;

                            cmd.Parameters.Add("@ProduccionId", SqlDbType.BigInt)
                                .Value = produccionId;

                            cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 256)
                                .Value = usuario;

                            int filas = await cmd.ExecuteNonQueryAsync();

                            if (filas == 0)
                            {
                                transaction.Rollback();
                                return false;
                            }
                        }

                        string sqlActualizar = @"
                    UPDATE dbo.PreasignacionPieles
                    SET FechaModificacion = SYSDATETIME(),
                        Usuario = @Usuario
                    WHERE PreasignacionId = @PreasignacionId
                      AND Estado = 'BORRADOR';";

                        using (SqlCommand cmd = new SqlCommand(
                            sqlActualizar, cn, transaction))
                        {
                            cmd.Parameters.Add("@PreasignacionId", SqlDbType.Int)
                                .Value = preasignacionId;

                            cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 256)
                                .Value = usuario;

                            await cmd.ExecuteNonQueryAsync();
                        }

                        transaction.Commit();
                        return true;
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw;
                    }
                }
            }
        }

        public async Task<bool> CancelarAsync(
            int preasignacionId,
            string usuario)
        {
            using (SqlConnection cn = new SqlConnection(_cadena))
            {
                await cn.OpenAsync();

                using (SqlTransaction transaction = cn.BeginTransaction())
                {
                    try
                    {
                        string sqlCancelar = @"
                    UPDATE dbo.PreasignacionPieles
                    SET Estado = 'CANCELADA',
                        FechaModificacion = SYSDATETIME()
                    WHERE PreasignacionId = @PreasignacionId
                      AND Usuario = @Usuario
                      AND Estado = 'BORRADOR';";

                        int filas;

                        using (SqlCommand cmd = new SqlCommand(
                            sqlCancelar, cn, transaction))
                        {
                            cmd.Parameters.Add("@PreasignacionId", SqlDbType.Int)
                                .Value = preasignacionId;

                            cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 256)
                                .Value = usuario;

                            filas = await cmd.ExecuteNonQueryAsync();
                        }

                        if (filas == 0)
                        {
                            transaction.Rollback();
                            return false;
                        }

                        string sqlLiberar = @"
                    UPDATE dbo.PreasignacionPielesDetalle
                    SET
                        EstadoDetalle = 'LIBERADA',
                        FechaLiberacion = SYSDATETIME()
                    WHERE PreasignacionId = @PreasignacionId
                      AND EstadoDetalle = 'RESERVADA';";

                        using (SqlCommand cmd = new SqlCommand(
                            sqlLiberar, cn, transaction))
                        {
                            cmd.Parameters.Add("@PreasignacionId", SqlDbType.Int)
                                .Value = preasignacionId;

                            await cmd.ExecuteNonQueryAsync();
                        }

                        transaction.Commit();
                        return true;
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw;
                    }
                }
            }
        }

        public async Task<bool> RegistrarMovimiento(
            long solicitudSurtido,
            string articuloId,
            string precio,
            int unidad)
        {
            var res = false;
            string folio = "";
            var consu= ConsultarOrdenesPieles();
            folio = consu
    .FirstOrDefault(item => item.SolicitudSurtidoId == solicitudSurtido)
    ?.Folio ?? "";
            


            string query = @"
        INSERT INTO TIF_CommerciaNET.dbo.Movimiento
        (
            EmpresaId,
            SucursalId,
            OperacionId,
            Folio,
            RenglonId,
            ArticuloId,
            Unidad,
            FactorUnidad,
            EmpaqueId,
            UnidadPendiente,
            UnidadBonificada,
            InventarioActual,
            PublicoInicial,
            PublicoFinal,
            CostoInicial,
            CostoFinal,
            CostoNeto,
            ImpuestoId,
            Impuesto,
            Descuento,
            IndicaCambioPrecio,
            IndicaInterfase,
            Estatus,
            FechaMovimiento,
            FechaHora,
            Impuesto2,
            Impuesto3
        )
        VALUES
        (
            'CARNG',
            'SUC02',
            'VREM',
            @Folio,
            '0',
            @ArticuloId,
            @Unidad,
            '1',
            'KG',
            '0',
            '1',
            '0',
            @PublicoInicial,
            @PublicoFinal,
            @CostoInicial,
            @CostoFinal,
            '0',
            '000',
            '0',
            '0',
            '1',
            '1',
            '',
            GETDATE(),
            GETDATE(),
            '0',
            '0'
        );";

            try
            {
                using (SqlConnection cn = new SqlConnection(_cadenatif))
                using (SqlCommand cmd = new SqlCommand(query, cn))
                {
                    cmd.Parameters.AddWithValue("@Folio", folio);
                    cmd.Parameters.AddWithValue("@ArticuloId", articuloId);
                    cmd.Parameters.AddWithValue("@Unidad", unidad);
                    cmd.Parameters.AddWithValue("@PublicoInicial", precio);
                    cmd.Parameters.AddWithValue("@PublicoFinal", precio);
                    cmd.Parameters.AddWithValue("@CostoInicial", precio);
                    cmd.Parameters.AddWithValue("@CostoFinal", precio);

                    cn.Open();

                    res = cmd.ExecuteNonQuery() > 0;
                }
            }
            catch (Exception ex)
            {
                // Puedes registrar el error en tu bitácora.
                res = false;
            }

            return res;
        }
    }
}

