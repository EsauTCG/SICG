/* Ejecutar una vez en la base SIGO antes de habilitar la pantalla Pieles2. */
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.PreasignacionPieles', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.PreasignacionPieles
        (
            PreasignacionId INT IDENTITY(1,1) NOT NULL
                CONSTRAINT PK_PreasignacionPieles PRIMARY KEY,
            OrdenVentaId INT NOT NULL,
            Usuario NVARCHAR(256) NOT NULL,
            Estado NVARCHAR(20) NOT NULL
                CONSTRAINT DF_PreasignacionPieles_Estado DEFAULT (N'BORRADOR'),
            FechaCreacion DATETIME2(0) NOT NULL
                CONSTRAINT DF_PreasignacionPieles_FechaCreacion DEFAULT (SYSDATETIME()),
            FechaModificacion DATETIME2(0) NOT NULL
                CONSTRAINT DF_PreasignacionPieles_FechaModificacion DEFAULT (SYSDATETIME())
        );
    END;

    IF OBJECT_ID(N'dbo.PreasignacionPielesDetalle', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.PreasignacionPielesDetalle
        (
            PreasignacionDetalleId INT IDENTITY(1,1) NOT NULL
                CONSTRAINT PK_PreasignacionPielesDetalle PRIMARY KEY,
            PreasignacionId INT NOT NULL,
            LoteId BIGINT NOT NULL,
            ProduccionId BIGINT NOT NULL,
            CodigoEtiqueta NVARCHAR(100) NOT NULL,
            PesoNeto DECIMAL(18,3) NOT NULL,
            EstadoDetalle NVARCHAR(20) NOT NULL
                CONSTRAINT DF_PreasignacionPielesDetalle_Estado DEFAULT (N'RESERVADA'),
            FechaLiberacion DATETIME2(0) NULL,
            CONSTRAINT FK_PreasignacionPielesDetalle_Cabecera
                FOREIGN KEY (PreasignacionId)
                REFERENCES dbo.PreasignacionPieles (PreasignacionId)
        );
    END;

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.PreasignacionPieles')
          AND name = N'UX_PreasignacionPieles_OrdenVenta_Borrador'
    )
    BEGIN
        CREATE UNIQUE INDEX UX_PreasignacionPieles_OrdenVenta_Borrador
            ON dbo.PreasignacionPieles (OrdenVentaId)
            WHERE Estado = N'BORRADOR';
    END;

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.PreasignacionPielesDetalle')
          AND name = N'UX_PreasignacionPielesDetalle_Produccion_Reservada'
    )
    BEGIN
        CREATE UNIQUE INDEX UX_PreasignacionPielesDetalle_Produccion_Reservada
            ON dbo.PreasignacionPielesDetalle (ProduccionId)
            WHERE EstadoDetalle = N'RESERVADA';
    END;

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.PreasignacionPielesDetalle')
          AND name = N'IX_PreasignacionPielesDetalle_Preasignacion_Estado'
    )
    BEGIN
        CREATE INDEX IX_PreasignacionPielesDetalle_Preasignacion_Estado
            ON dbo.PreasignacionPielesDetalle (PreasignacionId, EstadoDetalle)
            INCLUDE (LoteId, ProduccionId, CodigoEtiqueta, PesoNeto);
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
