/* Actualiza la tabla de asignaciones para separar proveedor, planta y tipo. */
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.ProveedorClasificacionCanal', N'U') IS NULL
    THROW 51011, 'No existe dbo.ProveedorClasificacionCanal.', 1;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.ProveedorClasificacionCanal', N'Planta') IS NULL
    BEGIN
        ALTER TABLE dbo.ProveedorClasificacionCanal
            ADD Planta NVARCHAR(10) NOT NULL
                CONSTRAINT DF_ProveedorClasificacionCanal_Planta DEFAULT (N'P1');

        ALTER TABLE dbo.ProveedorClasificacionCanal
            DROP CONSTRAINT DF_ProveedorClasificacionCanal_Planta;
    END;

    IF COL_LENGTH(N'dbo.ProveedorClasificacionCanal', N'TipoCanal') IS NULL
    BEGIN
        ALTER TABLE dbo.ProveedorClasificacionCanal
            ADD TipoCanal NVARCHAR(20) NOT NULL
                CONSTRAINT DF_ProveedorClasificacionCanal_TipoCanal DEFAULT (N'Canal');

        ALTER TABLE dbo.ProveedorClasificacionCanal
            DROP CONSTRAINT DF_ProveedorClasificacionCanal_TipoCanal;
    END;

    DECLARE @PrimaryKey SYSNAME;
    SELECT @PrimaryKey = kc.name
    FROM sys.key_constraints AS kc
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.ProveedorClasificacionCanal')
      AND kc.type = N'PK';

    IF @PrimaryKey IS NOT NULL
    BEGIN
        DECLARE @DropPrimaryKeySql NVARCHAR(MAX) =
            N'ALTER TABLE dbo.ProveedorClasificacionCanal DROP CONSTRAINT '
            + QUOTENAME(@PrimaryKey) + N';';
        EXEC sys.sp_executesql @DropPrimaryKeySql;
    END;

    IF NOT EXISTS
    (
        SELECT 1
        FROM sys.key_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.ProveedorClasificacionCanal')
          AND name = N'PK_ProveedorClasificacionCanal'
    )
    BEGIN
        ALTER TABLE dbo.ProveedorClasificacionCanal
            ADD CONSTRAINT PK_ProveedorClasificacionCanal
                PRIMARY KEY (ProveedorCodigo, Planta, TipoCanal, ArticuloId);
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0
        ROLLBACK TRANSACTION;

    THROW;
END CATCH;
