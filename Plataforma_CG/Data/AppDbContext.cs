using DocumentFormat.OpenXml.InkML;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data.Entities;
using Plataforma_CG.Models;
using Plataforma_CG.Models.Chat;
using Plataforma_CG.Models.Reportes;
using Plataforma_CG.Services;
using Plataforma_CG.ViewModels;
using Plataforma_CG.Views.Sidebar;

namespace Plataforma_CG.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        // =========================
        // ========== DBSETS =========
        // =========================

        public DbSet<PresupuestoVendedor> PresupuestoVendedor { get; set; }

        public DbSet<OrdenVenta> OrdenVenta { get; set; }
        public DbSet<OrdenVentaProducto> OrdenVentaProducto { get; set; }

        public DbSet<Presupuesto> Presupuestos { get; set; }
        public DbSet<Plataforma_CG.Models.PresupuestoCedis> PresupuestoCedis { get; set; } = default!;

        public DbSet<ArticuloSap> ArticuloSap { get; set; }
        public DbSet<ArticuloConsumiblesSap> ArticuloConsumiblesSap { get; set; }
        public DbSet<ArticuloConsumiblesSapAlmacen> ArticuloConsumiblesSapAlmacen { get; set; }
        public DbSet<CuentaContableSap> CuentasContablesSap { get; set; }
        public DbSet<SalidaProduccionDiaria> SalidasProduccionDiarias => Set<SalidaProduccionDiaria>();
        public DbSet<ProgramacionSalidasProduccion> ProgramacionSalidasProduccion => Set<ProgramacionSalidasProduccion>();
        public DbSet<EjecucionSalidasProduccion> EjecucionesSalidasProduccion => Set<EjecucionSalidasProduccion>();

        public DbSet<Presentacion> Presentacion { get; set; }
        public DbSet<ClienteSap> ClienteSap { get; set; }

        public DbSet<ImpresoraMuestra> ImpresoraMuestras { get; set; }

        public DbSet<CatalogoPrecioSap> CatalogoPrecioSap { get; set; }

        public DbSet<PedidoVenta> PedidoVenta { get; set; }
        public DbSet<PedidoVentaProducto> PedidoVentaProducto { get; set; }

        public DbSet<UsuarioSQL> UsuarioSQL { get; set; }
        public DbSet<UsuarioAD> UsuarioAD { get; set; }

        // Subpedido
        public DbSet<Subpedido> Subpedidos => Set<Subpedido>();
        public DbSet<SubpedidoProducto> SubpedidoProductos => Set<SubpedidoProducto>();

        public DbSet<Transferencia> Transferencias { get; set; }

        public DbSet<TransferenciaDetalle> TransferenciaDetalles { get; set; }

        public DbSet<Series> Series { get; set; }

        // Chat
        public DbSet<ChatArea> ChatAreas { get; set; }
        public DbSet<ChatConversacion> ChatConversaciones { get; set; }
        public DbSet<ChatMensaje> ChatMensajes { get; set; }

        // Logs / otros
        public DbSet<PresupuestoLineaHistorico> PresupuestoLineasHistorico { get; set; }
        public DbSet<EntregaSapLog> EntregaSapLogs { get; set; } = null!;
        public DbSet<InventarioScanEtiqueta> InventarioScanEtiquetas { get; set; } = null!;
        public DbSet<TransferenciaScanEtiqueta> TransferenciaScanEtiquetas { get; set; } = null!;
        public DbSet<PlanDeshueseKpiRow> PlanDeshueseKpiRows { get; set; } = null!;
        public DbSet<Plataforma_CG.Models.SkuConversion> SkuConversion { get; set; } = null!;

        public DbSet<Plantilla> Plantilla { get; set; }
        public DbSet<PlantillaGrupo> PlantillaGrupo { get; set; }
        public DbSet<SkuGrupo> SkuGrupo { get; set; }
        public DbSet<SkuGrupoItem> SkuGrupoItem { get; set; }

        public DbSet<AppSetting> AppSettings => Set<AppSetting>();

        public DbSet<PedidoTransferencia> PedidosTransferencia { get; set; }
        public DbSet<PedidoTransferenciaDetalle> PedidosTransferenciaDetalle { get; set; }

        // =========================
        // ======= VISTAS / DTO =====
        // =========================
        public DbSet<BalanceMasterView> BalanceMasterView { get; set; }
        public DbSet<Factor> Factor { get; set; }
        public DbSet<BalancePresupuestoView> BalancePresupuestoView { get; set; }
        public DbSet<BalancePlanProduccionView> BalancePlanProduccionView { get; set; }
        public DbSet<InventarioSigoView> InventarioSigoView { get; set; }
        public DbSet<ReportePresupuestoViewModel> ReportePresupuestoViewModel { get; set; }

        public DbSet<VOrdenesVentaPorVendedor> VOrdenesVentaPorVendedor { get; set; } = null!;

        public DbSet<DireccionCliente> DireccionesCliente { get; set; }

        public DbSet<RomaneoTransferenciasRowVM> RomaneoTransferencias { get; set; }

        public DbSet<PrecioLineasHistorico> PrecioLineasHistorico { get; set; }

        public DbSet<CreditoAutorizacionHistorico> CreditoAutorizacionHistorico { get; set; }

        public DbSet<ReglaComercial> ReglaComercial { get; set; }

        public DbSet<DemandaProducto> DemandaProducto { get; set; }

        public DbSet<DemandaUmbral> DemandaUmbral { get; set; }

        public DbSet<WhatsAppAPI> WhatsAppAPI => Set<WhatsAppAPI>();

        public DbSet<WhatsAppDestino> WhatsAppDestino => Set<WhatsAppDestino>();

        public DbSet<VentasHistoricas> VentasHistoricas { get; set; }

        public DbSet<ModulosSistema> ModulosSistema { get; set; }

        public DbSet<Perfil> Perfiles { get; set; }
        public DbSet<PerfilPermisoModulo> PerfilPermisoModulo { get; set; }

        public DbSet<InventarioSistemas> InventarioSistemas { get; set; }
        public DbSet<MovimientoInventario> MovimientoInventario { get; set; }
        public DbSet<RegistroHistorial> RegistroHistorial { get; set; }
        public DbSet<TransferenciaInventario> TransferenciasInventario { get; set; }
        public DbSet<MarcaInventario> MarcasInventario { get; set; }
        public DbSet<AreaInventario> AreasInventario { get; set; }
        public DbSet<UsuarioWifi> UsuariosWifi { get; set; }
        public DbSet<UsuarioWifiAuditoria> UsuariosWifiAuditoria { get; set; }
        public DbSet<UsuarioWifiReporteControl> UsuariosWifiReporteControl { get; set; }
        public DbSet<AuditoriaInventario> AuditoriasInventario { get; set; }
        public DbSet<ProveedorInventario> ProveedoresInventario { get; set; }

        // Inventario de Refacciones
        public DbSet<Refaccion> Refacciones { get; set; }
        public DbSet<RefaccionCategoria> RefaccionCategorias { get; set; }
        public DbSet<RefaccionUbicacion> RefaccionUbicaciones { get; set; }
public DbSet<RefaccionMaquina> RefaccionMaquinas { get; set; }
        public DbSet<RefaccionMovimiento> RefaccionMovimientos { get; set; }
        public DbSet<RefaccionSapDocumento> RefaccionSapDocumentos { get; set; }

        public DbSet<AuditoriaInventarioDetalle> AuditoriasInventarioDetalle { get; set; }
        public DbSet<AccionCorrectivaAuditoria> AccionesCorrectivasAuditoria { get; set; }

        public DbSet<ControlRedIp> ControlIPs { get; set; }
        public DbSet<AreaControlRed> AreasControlRed { get; set; }
        public DbSet<AreaIpControlRed> AreasIpControlRed { get; set; }
        public DbSet<VlanRed> VlanRedes { get; set; }
        public DbSet<LogMovimientoRed> LogsMovimientoRed { get; set; }
        public DbSet<PrecioCompetenciaSemana> PrecioCompetenciaSemana { get; set; }

        public DbSet<UsuarioModel> UsuariosAutoArticulos { get; set; }
        public DbSet<CategoriaModel> CategoriasAutoArticulos { get; set; }
        public DbSet<PermisoModel> PermisosAutoArticulos { get; set; }
        public DbSet<LogExcepcionModel> LogsExcepcionesArticulos { get; set; }
        public DbSet<PinArticulosModel> PinArticulos { get; set; }
        public DbSet<LogDanoEquipoModel> LogsDanosEquipos { get; set; }

        public DbSet<OrdenVentaMuestra> OrdenVentaMuestra { get; set; }


        public DbSet<ListaPreciosSap> ListaPreciosSap { get; set; }

        // Surtido (BD SIGO - solo lectura)
        public DbSet<SurtidoEncabezado> SurtidoEncabezado { get; set; }
        public DbSet<SurtidoDetalleTarima> SurtidoDetalleTarimas { get; set; }

        //==================================
        // Reporteador(Reportes)
        //Desmadre Diego
        //===================================
        public DbSet<OrdenVentaCabecera> OrdenVentaCabecera { get; set; }
        public DbSet<DetallesClientesCabecera> DetallesClientes { get; set; }
        public DbSet<TransferenciasDetallesCabecera> TransferenciasDetallesCabeceras { get; set; }

        public DbSet<UsuarioSerie> UsuarioSeries { get; set; }

        public DbSet<ProveedorSap> ProveedorSap { get; set; }
        public DbSet<CatTipoSku> CatalogoTiposSku { get; set; } = null!;
        public DbSet<PrecioCanalSemana> PreciosCanalesSemana { get; set; } = null!;
        public DbSet<TaraCanalProveedor> TarasCanalesProveedor { get; set; } = null!;
        public DbSet<PrecioCanalMovimiento> PreciosCanalesMovimientos { get; set; } = null!;
        public DbSet<ProveedorClasificacionCanal> ProveedoresClasificacionesCanal { get; set; } = null!;

        // Agregar dentro de AppDbContext:
        public DbSet<CompraTiSolicitud> CompraTiSolicitudes { get; set; }
        public DbSet<CompraTiDetalle> CompraTiDetalles { get; set; }
        public DbSet<CompraTiCotizacion> CompraTiCotizaciones { get; set; }
        public DbSet<CompraTiFactura> CompraTiFacturas { get; set; }
        public DbSet<CompraTiRecepcion> CompraTiRecepciones { get; set; }
        public DbSet<CompraTiAutorizacion> CompraTiAutorizaciones { get; set; }
        public DbSet<CompraTiBitacora> CompraTiBitacoras { get; set; }

        public DbSet<CompraTiOrdenCompraSap> CompraTiOrdenesCompraSap { get; set; }

        public DbSet<UsuarioPermisoModulo> UsuarioPermisoModulo { get; set; }

        public DbSet<CobranzaCompromiso> CobranzaCompromisos { get; set; }
        public DbSet<CobranzaCompromisoFactura> CobranzaCompromisoFacturas { get; set; }
        public DbSet<CobranzaCompromisoArchivo> CobranzaCompromisoArchivos { get; set; }

        public DbSet<CobranzaCompromisoHistorico> CobranzaCompromisoHistoricos { get; set; }
        public DbSet<CobranzaCompromisoPagoSap> CobranzaCompromisoPagosSap { get; set; }




        // =========================
        // ======= MODEL CONFIG =====
        // =========================
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<ProgramacionSalidasProduccion>(e =>
            {
                e.ToTable("ProgramacionSalidasProduccion");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).ValueGeneratedNever();
                e.Property(x => x.Hora).HasColumnType("time");
                e.Property(x => x.ModificadoPor).HasMaxLength(150);
                e.Property(x => x.ModificadoUtc).HasColumnType("datetime2");
            });
            modelBuilder.Entity<EjecucionSalidasProduccion>(e =>
            {
                e.ToTable("EjecucionSalidasProduccion");
                e.HasKey(x => x.Id);
                e.Property(x => x.Clave).HasMaxLength(100).IsRequired();
                e.Property(x => x.Origen).HasMaxLength(20).IsRequired();
                e.Property(x => x.Estado).HasMaxLength(20).IsRequired();
                e.Property(x => x.Usuario).HasMaxLength(150);
                e.Property(x => x.Mensaje).HasMaxLength(2000);
                e.Property(x => x.InicioUtc).HasColumnType("datetime2");
                e.Property(x => x.FinUtc).HasColumnType("datetime2");
                e.HasIndex(x => x.Clave).IsUnique();
                e.HasIndex(x => x.InicioUtc);
            });
            modelBuilder.Entity<SalidaProduccionDiaria>(e =>
            {
                e.ToTable("SalidaProduccionDetalleDiario");
                e.HasKey(x => x.Id);
                e.Property(x => x.Fecha).HasColumnType("date");
                e.Property(x => x.Cuenta).HasMaxLength(30).IsRequired();
                e.Property(x => x.Planta).HasMaxLength(100).IsRequired();
                e.Property(x => x.Area).HasMaxLength(100).IsRequired();
                e.Property(x => x.Almacen).HasMaxLength(50).IsRequired();
                e.Property(x => x.Sku).HasMaxLength(100).IsRequired();
                e.Property(x => x.Descripcion).HasMaxLength(254).IsRequired();
                e.Property(x => x.UnidadMedida).HasMaxLength(100).IsRequired();
                e.Property(x => x.Cantidad).HasColumnType("decimal(19,6)");
                e.Property(x => x.PrecioSap).HasColumnType("decimal(19,6)");
                e.Property(x => x.TotalLineaSap).HasColumnType("decimal(19,6)");
                e.Property(x => x.CostoInventarioSap).HasColumnType("decimal(19,6)");
                e.Property(x => x.ImporteDiarioSap).HasColumnType("decimal(19,6)");
                e.Property(x => x.ConsultadoUtc).HasColumnType("datetime2");
                e.HasIndex(x => new { x.Fecha, x.Cuenta, x.DocEntry, x.Linea }).IsUnique();
                e.HasIndex(x => new { x.Fecha, x.Cuenta, x.DocEntry })
                    .HasDatabaseName("UX_SalidaProduccionDetalleDiario_ImportePorFolio")
                    .IsUnique().HasFilter("[ImporteDiarioSap] IS NOT NULL");
            });

            // =========================
            // OrdenVenta ↔ OrdenVentaProducto
            // =========================
            modelBuilder.Entity<OrdenVenta>()
                .HasMany(o => o.Productos)
                .WithOne(p => p.Pedido)
                .HasForeignKey(p => p.PedidoId)
                .OnDelete(DeleteBehavior.Cascade);

            // 👇 Desactivar OUTPUT para OrdenVentaProducto (tú ya lo necesitabas)
            modelBuilder.Entity<OrdenVentaProducto>()
                .ToTable(tb => tb.UseSqlOutputClause(false));

            // =========================
            // PedidoVentaProducto
            // =========================
            modelBuilder.Entity<PedidoVentaProducto>(e =>
            {
                e.ToTable("PedidoVentaProducto");
                e.HasKey(x => x.Id);

                e.Property(x => x.ProductoCodigo).HasMaxLength(50);
                e.Property(x => x.ProductoNombre).HasMaxLength(200);

                e.Property(x => x.Almacen)
                    .HasColumnName("Almacen")
                    .HasMaxLength(50)
                    .IsUnicode(true)
                    .ValueGeneratedNever();
            });

            // =========================
            // PedidoVenta ↔ PedidoVentaProducto
            // =========================
            modelBuilder.Entity<PedidoVenta>(e =>
            {
                e.ToTable("PedidoVenta");
                e.HasKey(x => x.Id);

                e.Property(x => x.OrdenVentaConsecutivo).HasMaxLength(50);
                e.Property(x => x.Cliente).HasMaxLength(200);
                e.Property(x => x.Vendedor).HasMaxLength(100);
                e.Property(x => x.AlmacenSurtir).HasMaxLength(50);
                e.Property(x => x.ObservacionGestion).HasMaxLength(1000);

                e.Property(x => x.TotalImporte).HasColumnType("decimal(18,2)");
                e.Property(x => x.TotalPeso).HasColumnType("decimal(18,3)");

                e.HasMany(x => x.Productos)
                    .WithOne(x => x.PedidoVenta)
                    .HasForeignKey(x => x.PedidoVentaId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.OrdenVentaId);
            });
            // =========================
            // Subpedido (✅ SOLO UNA VEZ)
            // =========================
            modelBuilder.Entity<Subpedido>(e =>
            {
                e.ToTable("Subpedido");
                e.HasKey(x => x.Id);

                e.Property(x => x.ConsecutivoOV).HasMaxLength(50);
                e.Property(x => x.SubFolio).HasMaxLength(70);
                e.Property(x => x.Almacen).HasMaxLength(50);
                e.Property(x => x.Cliente).HasMaxLength(200);
                e.Property(x => x.Vendedor).HasMaxLength(200);

                e.Property(x => x.TotalPeso).HasColumnType("decimal(18,3)");
                e.Property(x => x.TotalImporte).HasColumnType("decimal(18,2)");

                e.HasIndex(x => x.OrdenVentaId);
                e.HasIndex(x => new { x.OrdenVentaId, x.SubFolio }).IsUnique(false);

                // ✅ Usa navegación si existe; si NO existe, esto compila igual si la prop está en clase
                e.HasOne(x => x.OrdenVenta)
                 .WithMany() // o .WithMany(o => o.Subpedidos) si lo tienes en OrdenVenta
                 .HasForeignKey(x => x.OrdenVentaId)
                 .OnDelete(DeleteBehavior.Cascade);
            });

            // =========================
            // Chat: Area -> Conversaciones -> Mensajes
            // =========================
            modelBuilder.Entity<ChatArea>()
                .HasMany(a => a.Conversaciones)
                .WithOne(c => c.Area)
                .HasForeignKey(c => c.IdArea);

            modelBuilder.Entity<ChatConversacion>()
                .HasMany(c => c.Mensajes)
                .WithOne(m => m.Conversacion)
                .HasForeignKey(m => m.IdConversacion);

            // =========================
            // EntregaSapLog
            // =========================
            modelBuilder.Entity<EntregaSapLog>(e =>
            {
                e.ToTable("EntregaSapLog");
                e.HasIndex(x => new { x.Referencia, x.Source }).IsUnique();

                e.Property(x => x.Referencia).HasMaxLength(80).IsRequired();
                e.Property(x => x.Source).HasMaxLength(10).IsRequired();
                e.Property(x => x.Mensaje).HasMaxLength(300);
                e.Property(x => x.Usuario).HasMaxLength(80);
                e.Property(x => x.FechaIntento).HasColumnType("datetime2(0)");
            });

            // =========================
            // InventarioScanEtiqueta
            // =========================
            modelBuilder.Entity<InventarioScanEtiqueta>(e =>
            {
                e.ToTable("InventarioScanEtiqueta");
                e.HasKey(x => x.Id);

                e.HasIndex(x => new { x.Almacen, x.CodigoEtiqueta }).IsUnique();

                e.Property(x => x.Almacen).HasMaxLength(20).IsRequired();
                e.Property(x => x.CodigoEtiqueta).HasMaxLength(60).IsRequired();
                e.Property(x => x.Sku).HasMaxLength(60).IsRequired();
                e.Property(x => x.Origen).HasMaxLength(10).IsRequired();
                e.Property(x => x.Usuario).HasMaxLength(120);
            });

            // =========================
            // TransferenciaScanEtiqueta
            // =========================
            modelBuilder.Entity<TransferenciaScanEtiqueta>(e =>
            {
                e.ToTable("TransferenciaScanEtiqueta");
                e.HasKey(x => x.Id);

                e.Property(x => x.Sku).HasMaxLength(30).IsRequired();
                e.Property(x => x.CodigoEtiqueta).HasMaxLength(80).IsRequired();
                e.Property(x => x.Usuario).HasMaxLength(120);
                e.Property(x => x.TarimaCodigo).HasMaxLength(50).IsRequired();
            });

            // =========================
            // Plantillas / Grupos
            // =========================
            modelBuilder.Entity<Plantilla>(e =>
            {
                e.ToTable("Plantilla");
                e.HasKey(x => x.PlantillaId);
                e.Property(x => x.Codigo).HasMaxLength(20);
            });

            modelBuilder.Entity<SkuGrupo>(e =>
            {
                e.ToTable("SkuGrupo");
                e.HasKey(x => x.GrupoId);
                e.Property(x => x.MasterSku).HasMaxLength(50);
            });

            modelBuilder.Entity<SkuGrupoItem>(e =>
            {
                e.ToTable("SkuGrupoItem");
                e.HasKey(x => new { x.GrupoId, x.Sku }); // ✅ compuesto
                e.Property(x => x.Sku).HasMaxLength(50);
                e.Property(x => x.ParentSku).HasMaxLength(50);
                e.Property(x => x.TipoRelacion).HasMaxLength(20);
            });

            modelBuilder.Entity<PlantillaGrupo>(e =>
            {
                e.ToTable("PlantillaGrupo");
                e.HasKey(x => new { x.PlantillaId, x.GrupoId }); // ✅ compuesto
            });

            // =========================
            // AppSettings
            // =========================
            modelBuilder.Entity<AppSetting>(e =>
            {
                e.ToTable("AppSettings");
                e.HasKey(x => x.Key);
                e.Property(x => x.Key).HasMaxLength(100);
                e.Property(x => x.Value).HasMaxLength(400).IsRequired();
                e.Property(x => x.UpdatedBy).HasMaxLength(256);
                e.Property(x => x.RowVer).IsRowVersion();
            });

            modelBuilder.Entity<EmbarqueDocumento>()
            .HasOne(ed => ed.Embarque)
            .WithMany(e => e.Documentos)
            .HasForeignKey(ed => ed.EmbarqueId);

            modelBuilder.Entity<PedidoTransferencia>(e =>
            {
                e.ToTable("PedidosTransferencia");
                e.HasKey(x => x.Id);

                e.Property(x => x.Consecutivo)
                    .HasMaxLength(20)
                    .IsRequired();

                e.Property(x => x.Destino)
                    .HasMaxLength(50)
                    .IsRequired();

                e.Property(x => x.Observacion)
                    .HasMaxLength(500);

                e.Property(x => x.UsuarioSolicita)
                    .HasMaxLength(100);

                e.HasMany(x => x.Detalles)
                    .WithOne(x => x.PedidoTransferencia)
                    .HasForeignKey(x => x.PedidoTransferenciaId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<PedidoTransferenciaDetalle>(e =>
            {
                e.ToTable("PedidosTransferenciaDetalle");
                e.HasKey(x => x.Id);

                e.Property(x => x.ProductoCodigo)
                    .HasMaxLength(30)
                    .IsRequired();

                e.Property(x => x.CantidadKg)
                    .HasColumnType("decimal(18,4)");

                e.HasIndex(x => x.PedidoTransferenciaId);
            });

            // =========================
            // ===== VISTAS / NO KEY =====
            // =========================
            modelBuilder.Entity<BalanceMasterView>().HasNoKey();
            modelBuilder.Entity<Factor>().HasNoKey();
            modelBuilder.Entity<BalancePresupuestoView>().HasNoKey();
            modelBuilder.Entity<BalancePlanProduccionView>().HasNoKey();
            modelBuilder.Entity<InventarioSigoView>().HasNoKey();
            modelBuilder.Entity<ReportePresupuestoViewModel>().HasNoKey();

            modelBuilder.Entity<PresupuestoCedisView>().HasNoKey().ToView(null);
            modelBuilder.Entity<OrdenParaMapaView>().HasNoKey();
            modelBuilder.Entity<PalletParaMapaDto>().HasNoKey().ToView(null);

            modelBuilder.Entity<VOrdenesVentaPorVendedor>(e =>
            {
                e.HasNoKey();
                e.ToView("VOrdenesVentaPorVendedor");
            });

            modelBuilder.Entity<PlanDeshueseKpiRow>().HasNoKey();

            modelBuilder.Entity<PlanProduccionRealRow>(e =>
            {
                e.HasNoKey();
                e.ToView(null);
            });

            modelBuilder.Entity<RomaneoTransferenciasRowVM>(e =>
            {
                e.HasNoKey();
                e.ToView("RomaneoTransferencias", "dbo"); // nombre EXACTO de la vista SQL
            });

            modelBuilder.Entity<VentasHistoricas>(entity =>
            {
                entity.ToTable("VentasHistoricas");
                entity.HasNoKey();

                entity.Property(e => e.ClienteID).HasColumnName("ClienteID");
                entity.Property(e => e.SKU).HasColumnName("SKU");
                entity.Property(e => e.Peso).HasColumnName("Peso");
            });

            modelBuilder.Entity<VentaRealRow>().HasNoKey();

            // Surtido (BD SIGO - solo lectura, keyless)
            modelBuilder.Entity<SurtidoEncabezado>().HasNoKey();
            modelBuilder.Entity<SurtidoDetalleTarima>().HasNoKey();

            modelBuilder.Entity<PermisoModel>()
            .HasKey(p => new { p.UsuarioId, p.CategoriaId });


            //===========================
            //===   Reporteador       ===
            //===========================
            // Vista OrdenVentaCabecera
            modelBuilder.Entity<OrdenVentaCabecera>(entity =>
            {
                entity.HasNoKey();

                entity.ToView("vw_OrdenVentaCabecera");
            });

            //Vista DetallesClientes
            modelBuilder.Entity<DetallesClientesCabecera>(entity =>
            {
                entity.HasNoKey();

                entity.ToView("vw_DetallesClientes");
            });

            //Vista TransferenciaDetalles
            modelBuilder.Entity<TransferenciasDetallesCabecera>(entity =>
            {
                entity.HasNoKey();

                entity.ToView("vw_TransferenciasDetalles_P");
            });

            modelBuilder.Entity<UsuarioSerie>(e =>
            {
                e.ToTable("UsuarioSerie");
                e.HasKey(x => x.Id);

                e.HasIndex(x => new { x.UsuarioId, x.SerieId })
                    .IsUnique();

                e.HasOne(x => x.Usuario)
                    .WithMany(x => x.UsuarioSeries)
                    .HasForeignKey(x => x.UsuarioId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasOne(x => x.Serie)
                    .WithMany()
                    .HasForeignKey(x => x.SerieId)
                    .OnDelete(DeleteBehavior.Restrict);
            });


            modelBuilder.Entity<ProveedorSap>(entity =>
            {
                entity.ToTable("ProveedorSap");
                entity.HasKey(x => x.Proveedor);

                entity.Property(x => x.Proveedor).HasMaxLength(30);
                entity.Property(x => x.NombreProveedor).HasMaxLength(200);
                entity.Property(x => x.NombreExtranjero).HasMaxLength(200);
                entity.Property(x => x.RFC).HasMaxLength(30);
                entity.Property(x => x.Telefono).HasMaxLength(50);
                entity.Property(x => x.Celular).HasMaxLength(50);
                entity.Property(x => x.Correo).HasMaxLength(150);
                entity.Property(x => x.Moneda).HasMaxLength(10);
                entity.Property(x => x.GrupoNombre).HasMaxLength(150);
                entity.Property(x => x.CondicionPagoNombre).HasMaxLength(150);
                entity.Property(x => x.SaldoCuenta).HasColumnType("decimal(19,6)");
                entity.Property(x => x.Direccion).HasMaxLength(250);
                entity.Property(x => x.Ciudad).HasMaxLength(100);
                entity.Property(x => x.Estado).HasMaxLength(100);
                entity.Property(x => x.Pais).HasMaxLength(100);
                entity.Property(x => x.CodigoPostal).HasMaxLength(20);
            });

            modelBuilder.Entity<PrecioCanalSemana>(entity =>
            {
                entity.ToTable("PrecioCanalSemana");
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ProveedorCodigo).HasMaxLength(30).IsRequired();
                entity.Property(x => x.ArticuloId).HasMaxLength(20).IsRequired();
                entity.Property(x => x.Planta).HasMaxLength(10).IsRequired();
                entity.Property(x => x.TipoCanal).HasMaxLength(20).IsRequired();
                entity.Property(x => x.FechaInicioSemana).HasColumnType("date");
                entity.Property(x => x.Sexo).HasMaxLength(1).IsRequired();
                entity.Property(x => x.Precio).HasColumnType("decimal(19,4)");
                entity.Property(x => x.UsuarioRegistro).HasMaxLength(150);
                entity.HasIndex(x => new
                {
                    x.ProveedorCodigo,
                    x.ArticuloId,
                    x.Planta,
                    x.TipoCanal,
                    x.FechaInicioSemana,
                    x.Sexo
                }).IsUnique();
            });

            modelBuilder.Entity<TaraCanalProveedor>(entity =>
            {
                entity.ToTable("TaraCanalProveedor");
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ProveedorCodigo).HasMaxLength(30).IsRequired();
                entity.Property(x => x.ArticuloId).HasMaxLength(20).IsRequired();
                entity.Property(x => x.Planta).HasMaxLength(10).IsRequired();
                entity.Property(x => x.TipoCanal).HasMaxLength(20).IsRequired();
                entity.Property(x => x.TaraPorcentaje).HasColumnType("decimal(5,2)");
                entity.Property(x => x.UsuarioModificacion).HasMaxLength(150);
                entity.HasIndex(x => new
                {
                    x.ProveedorCodigo,
                    x.ArticuloId,
                    x.Planta,
                    x.TipoCanal
                }).IsUnique();
            });

            modelBuilder.Entity<PrecioCanalMovimiento>(entity =>
            {
                entity.ToTable("PrecioCanalMovimiento");
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ProveedorCodigo).HasMaxLength(30).IsRequired();
                entity.Property(x => x.ArticuloId).HasMaxLength(20).IsRequired();
                entity.Property(x => x.Planta).HasMaxLength(10).IsRequired();
                entity.Property(x => x.TipoCanal).HasMaxLength(20).IsRequired();
                entity.Property(x => x.CampoModificado).HasMaxLength(15).IsRequired();
                entity.Property(x => x.Sexo).HasMaxLength(1);
                entity.Property(x => x.FechaInicioSemana).HasColumnType("date");
                entity.Property(x => x.ValorAnterior).HasColumnType("decimal(19,4)");
                entity.Property(x => x.ValorNuevo).HasColumnType("decimal(19,4)");
                entity.Property(x => x.Usuario).HasMaxLength(150);
                entity.HasIndex(x => new
                {
                    x.ProveedorCodigo,
                    x.Planta,
                    x.TipoCanal,
                    x.FechaMovimiento
                });
            });

            modelBuilder.Entity<ProveedorClasificacionCanal>(entity =>
            {
                entity.ToTable("ProveedorClasificacionCanal");
                entity.HasKey(x => new
                {
                    x.ProveedorCodigo,
                    x.Planta,
                    x.TipoCanal,
                    x.ArticuloId
                });
                entity.Property(x => x.ProveedorCodigo).HasMaxLength(30).IsRequired();
                entity.Property(x => x.Planta).HasMaxLength(10).IsRequired();
                entity.Property(x => x.TipoCanal).HasMaxLength(20).IsRequired();
                entity.Property(x => x.ArticuloId).HasMaxLength(20).IsRequired();
                entity.Property(x => x.UsuarioAsignacion).HasMaxLength(150);
            });

            modelBuilder.Entity<CatTipoSku>(entity =>
            {
                entity.ToTable("CatTipoSKU");
                entity.HasKey(item => item.IdTipoSKU);
                entity.Property(item => item.IdTipoSKU).HasColumnName("IdTipoSKU");
                entity.Property(item => item.Descripcion)
                    .HasColumnName("Descripcion")
                    .IsUnicode(false)
                    .IsRequired();
            });


            // =========================
            // Compras TI
            // =========================
            modelBuilder.Entity<CompraTiSolicitud>(e =>
            {
                e.ToTable("CompraTiSolicitud");
                e.HasKey(x => x.Id);

                e.HasIndex(x => x.Folio).IsUnique();
                e.HasIndex(x => x.SolicitudSap).IsUnique();
                e.HasIndex(x => new { x.Estatus, x.FechaCreacion });
                e.HasIndex(x => new { x.ProveedorSapCodigo, x.FechaCreacion });

                e.Property(x => x.SubtotalCotizado).HasColumnType("decimal(19,4)");
                e.Property(x => x.IvaCotizado).HasColumnType("decimal(19,4)");
                e.Property(x => x.TotalCotizado).HasColumnType("decimal(19,4)");
                e.Property(x => x.SubtotalFactura).HasColumnType("decimal(19,4)");
                e.Property(x => x.IvaFactura).HasColumnType("decimal(19,4)");
                e.Property(x => x.TotalFactura).HasColumnType("decimal(19,4)");
                e.Property(x => x.DiferenciaFacturaCotizacion).HasColumnType("decimal(19,4)");

                e.Property(x => x.FechaLiberacionPago).HasColumnType("datetime2(0)");
                e.Property(x => x.FechaCreacion).HasColumnType("datetime2(0)");
                e.Property(x => x.FechaModificacion).HasColumnType("datetime2(0)");

                e.Property(x => x.RowVersion)
                    .IsRowVersion()
                    .IsConcurrencyToken();
            });

            modelBuilder.Entity<CompraTiDetalle>(e =>
            {
                e.ToTable("CompraTiDetalle");
                e.HasKey(x => x.Id);
                e.HasIndex(x => x.SolicitudId);

                e.Property(x => x.CantidadSolicitada).HasColumnType("decimal(19,4)");
                e.Property(x => x.CantidadRecibida).HasColumnType("decimal(19,4)");
                e.Property(x => x.PrecioUnitarioCotizado).HasColumnType("decimal(19,4)");
                e.Property(x => x.PrecioUnitarioFacturado).HasColumnType("decimal(19,4)");

                e.HasOne<CompraTiSolicitud>()
                    .WithMany()
                    .HasForeignKey(x => x.SolicitudId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<CompraTiCotizacion>(e =>
            {
                e.ToTable("CompraTiCotizacion");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.SolicitudId, x.FechaRegistro });

                e.Property(x => x.FechaCotizacion).HasColumnType("date");
                e.Property(x => x.VigenciaHasta).HasColumnType("date");
                e.Property(x => x.Subtotal).HasColumnType("decimal(19,4)");
                e.Property(x => x.Iva).HasColumnType("decimal(19,4)");
                e.Property(x => x.Total).HasColumnType("decimal(19,4)");
                e.Property(x => x.HashSha256)
                    .HasColumnType("char(64)")
                    .IsUnicode(false);
                e.Property(x => x.FechaRegistro).HasColumnType("datetime2(0)");

                e.HasOne<CompraTiSolicitud>()
                    .WithMany()
                    .HasForeignKey(x => x.SolicitudId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<CompraTiFactura>(e =>
            {
                e.ToTable("CompraTiFactura");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.SolicitudId, x.FechaRegistro });
                e.HasIndex(x => x.Uuid)
                    .IsUnique()
                    .HasFilter("[Uuid] <> ''");

                e.Property(x => x.FechaFactura).HasColumnType("date");
                e.Property(x => x.Subtotal).HasColumnType("decimal(19,4)");
                e.Property(x => x.Iva).HasColumnType("decimal(19,4)");
                e.Property(x => x.Total).HasColumnType("decimal(19,4)");
                e.Property(x => x.DiferenciaContraCotizacion).HasColumnType("decimal(19,4)");
                e.Property(x => x.FechaRegistro).HasColumnType("datetime2(0)");

                e.HasOne<CompraTiSolicitud>()
                    .WithMany()
                    .HasForeignKey(x => x.SolicitudId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<CompraTiRecepcion>(e =>
            {
                e.ToTable("CompraTiRecepcion");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.SolicitudId, x.FechaRecepcion });
                e.Property(x => x.FechaRecepcion).HasColumnType("datetime2(0)");

                e.HasOne<CompraTiSolicitud>()
                    .WithMany()
                    .HasForeignKey(x => x.SolicitudId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<CompraTiAutorizacion>(e =>
            {
                e.ToTable("CompraTiAutorizacion");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.SolicitudId, x.Fecha });
                e.Property(x => x.Fecha).HasColumnType("datetime2(0)");

                e.HasOne<CompraTiSolicitud>()
                    .WithMany()
                    .HasForeignKey(x => x.SolicitudId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<CompraTiBitacora>(e =>
            {
                e.ToTable("CompraTiBitacora");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.SolicitudId, x.Fecha });
                e.Property(x => x.Fecha).HasColumnType("datetime2(0)");

                e.HasOne<CompraTiSolicitud>()
                    .WithMany()
                    .HasForeignKey(x => x.SolicitudId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<CompraTiOrdenCompraSap>(e =>
            {
                e.ToTable("CompraTiOrdenCompraSap");
                e.HasKey(x => x.Id);

                e.HasIndex(x => new { x.SolicitudId, x.DocEntry })
                    .IsUnique();

                e.HasIndex(x => new { x.DocNum, x.Activa });

                e.Property(x => x.FechaDocumento)
                    .HasColumnType("date");

                e.Property(x => x.FechaEntrega)
                    .HasColumnType("date");

                e.Property(x => x.Total)
                    .HasColumnType("decimal(19,4)");

                e.Property(x => x.FechaUltimaConsulta)
                    .HasColumnType("datetime2(0)");

                e.HasOne<CompraTiSolicitud>()
                    .WithMany()
                    .HasForeignKey(x => x.SolicitudId)
                    .OnDelete(DeleteBehavior.Restrict);
            });


            // =========================
            // Inventario de Refacciones
            // =========================
            modelBuilder.Entity<RefaccionCategoria>(e =>
            {
                e.ToTable("RefaccionCategoria");
                e.HasKey(x => x.Id);
                e.Property(x => x.Nombre).HasMaxLength(100).IsRequired();
                e.Property(x => x.UsuarioCreacion).HasMaxLength(120);
                e.HasIndex(x => x.Nombre).IsUnique();
            });

            modelBuilder.Entity<RefaccionUbicacion>(e =>
            {
                e.ToTable("RefaccionUbicacion");
                e.HasKey(x => x.Id);
                e.Property(x => x.Nombre).HasMaxLength(150).IsRequired();
                e.Property(x => x.UsuarioCreacion).HasMaxLength(120);
                e.HasIndex(x => x.Nombre).IsUnique();
            });

            modelBuilder.Entity<RefaccionMaquina>(e =>
            {
                e.ToTable("RefaccionMaquina");
                e.HasKey(x => x.Id);
                e.Property(x => x.Nombre).HasMaxLength(150).IsRequired();
                e.Property(x => x.UsuarioCreacion).HasMaxLength(120);
                e.HasIndex(x => x.Nombre).IsUnique();
            });

            modelBuilder.Entity<Refaccion>(e =>
            {
                e.ToTable("Refaccion");
                e.HasKey(x => x.Id);
                e.Property(x => x.Sku).HasMaxLength(50).IsRequired();
                e.Property(x => x.Planta).HasMaxLength(10);
                e.Property(x => x.Descripcion).HasMaxLength(200).IsRequired();
                e.Property(x => x.StockMinimo).HasColumnType("decimal(18,4)");
                e.Property(x => x.StockMaximo).HasColumnType("decimal(18,4)");
                e.Property(x => x.Costo).HasColumnType("decimal(18,2)");
                e.Property(x => x.CodigoEtiqueta).HasMaxLength(80);
                e.Property(x => x.FotoUrl).HasMaxLength(300);
                e.Property(x => x.UsuarioCreacion).HasMaxLength(120);
                e.Property(x => x.UsuarioModificacion).HasMaxLength(120);
                e.Property(x => x.FechaCreacion).HasColumnType("datetime2(0)");
                e.Property(x => x.FechaModificacion).HasColumnType("datetime2(0)");
                e.HasIndex(x => new { x.Sku, x.Planta }).IsUnique();

                e.HasOne(x => x.Categoria)
                    .WithMany()
                    .HasForeignKey(x => x.CategoriaId)
                    .OnDelete(DeleteBehavior.Restrict);

                e.HasOne(x => x.Ubicacion)
                    .WithMany()
                    .HasForeignKey(x => x.UbicacionId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<ArticuloConsumiblesSapAlmacen>(e =>
            {
                e.ToTable("ArticuloConsumiblesSapAlmacen");
                e.HasKey(x => x.Id);
                e.Property(x => x.ProductoCodigo).HasMaxLength(100).IsRequired();
                e.Property(x => x.WarehouseCode).HasMaxLength(20).IsRequired();
                e.Property(x => x.Stock).HasColumnType("decimal(18,4)");
                e.Property(x => x.Comprometido).HasColumnType("decimal(18,4)");
                e.Property(x => x.Pedido).HasColumnType("decimal(18,4)");
                e.Property(x => x.Disponible).HasColumnType("decimal(18,4)");
                e.Property(x => x.FechaModificacion).HasColumnType("datetime2(0)");
                e.HasIndex(x => new { x.ProductoCodigo, x.WarehouseCode }).IsUnique();
            });

            modelBuilder.Entity<RefaccionMovimiento>(e =>
            {
                e.ToTable("RefaccionMovimiento");
                e.HasKey(x => x.Id);
                e.Property(x => x.Tipo).HasMaxLength(20).IsRequired();
                e.Property(x => x.Folio).HasMaxLength(60);
                e.Property(x => x.Referencia).HasMaxLength(100);
                e.Property(x => x.MaquinaDestino).HasMaxLength(150);
                e.Property(x => x.Comentario).HasMaxLength(300);
                e.Property(x => x.Usuario).HasMaxLength(120);
                e.Property(x => x.Fecha).HasColumnType("datetime2(0)");
                e.HasIndex(x => new { x.RefaccionId, x.Fecha });
                e.HasIndex(x => x.Folio);

                e.HasOne(x => x.Refaccion)
                    .WithMany()
                    .HasForeignKey(x => x.RefaccionId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<RefaccionSapDocumento>(e =>
            {
                e.ToTable("RefaccionSapDocumento");
                e.HasKey(x => x.Id);
                e.Property(x => x.TipoMovimiento).HasMaxLength(30).IsRequired();
                e.Property(x => x.Folio).HasMaxLength(60).IsRequired();
                e.Property(x => x.Estado).HasMaxLength(40).IsRequired();
                e.Property(x => x.Usuario).HasMaxLength(120).IsRequired();
                e.Property(x => x.Referencia).HasMaxLength(250);
                e.Property(x => x.Comentario).HasMaxLength(1000);
                e.Property(x => x.JsonSap).HasColumnType("nvarchar(max)").IsRequired();
                e.Property(x => x.Error).HasColumnType("nvarchar(max)");
                e.Property(x => x.RespuestaSap).HasColumnType("nvarchar(max)");
                e.Property(x => x.JefeAreaUsuario).HasMaxLength(120);
                e.Property(x => x.JefeAreaComentario).HasMaxLength(500);
                e.Property(x => x.ContaduriaUsuario).HasMaxLength(120);
                e.Property(x => x.ContaduriaComentario).HasMaxLength(500);
                e.Property(x => x.FechaCreacion).HasColumnType("datetime2(0)");
                e.Property(x => x.FechaNecesaria).HasColumnType("date");
                e.Property(x => x.FechaEnvio).HasColumnType("datetime2(0)");
                e.HasIndex(x => new { x.TipoMovimiento, x.Folio }).IsUnique();
                e.HasIndex(x => new { x.TipoMovimiento, x.Estado, x.FechaCreacion });
                e.HasIndex(x => new { x.SolicitudCompraId, x.OrdenCompraDocEntry });
            });

        }

    }
}
