/*
    Actualiza el esquema del módulo Usuarios Wi-Fi para cifrado de credenciales
    y auditoría. Ejecutar en la misma base que contiene dbo.UsuariosWifi.

    El cifrado de contraseñas existentes lo realiza la aplicación al abrir el
    módulo, usando las claves persistentes de ASP.NET Data Protection.
*/

IF OBJECT_ID(N'dbo.UsuariosWifi', N'U') IS NULL
    THROW 51000, N'No se encontró dbo.UsuariosWifi en esta base de datos.', 1;

ALTER TABLE dbo.UsuariosWifi
    ALTER COLUMN Contrasena NVARCHAR(1024) NOT NULL;

IF OBJECT_ID(N'dbo.UsuariosWifiAuditoria', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.UsuariosWifiAuditoria
    (
        Id INT IDENTITY(1,1) NOT NULL
            CONSTRAINT PK_UsuariosWifiAuditoria PRIMARY KEY,
        UsuarioWifiId INT NULL,
        NombreCompleto NVARCHAR(150) NOT NULL,
        NumeroEmpleado NVARCHAR(20) NOT NULL,
        Accion NVARCHAR(400) NOT NULL,
        RealizadoPor NVARCHAR(256) NOT NULL,
        Fecha DATETIME2(0) NOT NULL
            CONSTRAINT DF_UsuariosWifiAuditoria_Fecha DEFAULT (SYSUTCDATETIME())
    );

    CREATE INDEX IX_UsuariosWifiAuditoria_Fecha
        ON dbo.UsuariosWifiAuditoria (Fecha DESC);

    CREATE INDEX IX_UsuariosWifiAuditoria_UsuarioWifiId
        ON dbo.UsuariosWifiAuditoria (UsuarioWifiId, Fecha DESC);
END;

ALTER TABLE dbo.UsuariosWifiAuditoria
    ALTER COLUMN Accion NVARCHAR(400) NOT NULL;
