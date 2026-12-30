using ClosedXML.Excel;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Plataforma_CG.Services
{
    public static class ImportadorUsuariosWifiExcel
    {
        public const int MaxFilas = 2000;
        public const int MaxBytes = 5 * 1024 * 1024;

        public static List<FilaWifiExcel> Leer(Stream archivo)
        {
            using (var zip = new ZipArchive(archivo, ZipArchiveMode.Read, leaveOpen: true))
            {
                if (zip.Entries.Count > 2000 || zip.Entries.Sum(e => e.Length) > 30 * 1024 * 1024)
                    throw new InvalidDataException("El contenido del archivo Excel excede el tamaño permitido.");
            }
            archivo.Position = 0;
            using var libro = new XLWorkbook(archivo);
            var hoja = libro.Worksheets.FirstOrDefault()
                ?? throw new InvalidDataException("El archivo no contiene hojas.");
            var ultimaFila = hoja.LastRowUsed(XLCellsUsedOptions.Contents)?.RowNumber() ?? 0;
            if (ultimaFila < 2 || ultimaFila > MaxFilas + 1)
                throw new InvalidDataException($"El archivo debe contener entre 1 y {MaxFilas} filas de datos.");

            var columnas = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var celda in hoja.Row(1).CellsUsed())
            {
                var encabezado = Normalizar(celda.GetString());
                if (!string.IsNullOrEmpty(encabezado)) columnas.TryAdd(encabezado, celda.Address.ColumnNumber);
            }
            if (!columnas.ContainsKey("cuenta") || !columnas.ContainsKey("contrasena"))
                throw new InvalidDataException("La primera fila debe incluir Cuenta y Contraseña.");

            string Valor(int fila, string columna)
            {
                if (!columnas.TryGetValue(columna, out var numero)) return "";
                var celda = hoja.Cell(fila, numero);
                if (celda.HasFormula) throw new InvalidDataException($"La fila {fila} contiene fórmulas en campos de importación.");
                return celda.GetFormattedString(CultureInfo.InvariantCulture);
            }

            var filas = new List<FilaWifiExcel>();
            for (var numero = 2; numero <= ultimaFila; numero++)
            {
                var cuenta = Valor(numero, "cuenta").Trim();
                var clave = Valor(numero, "contrasena");
                if (cuenta.Length == 0 && string.IsNullOrWhiteSpace(clave)) continue;
                var nombre = string.Join(" ", new[] { Valor(numero, "nombre").Trim(), Valor(numero, "apellido").Trim() }.Where(x => x.Length > 0));
                var area = cuenta.Split('.', 2)[0].Trim();
                var estadoOrigen = Valor(numero, "estado").Trim();
                var enUso = Normalizar(estadoOrigen) == "en uso";
                var deshabilitado = Normalizar(Valor(numero, "deshabilitado"));
                var error = cuenta.Length == 0 ? "Falta Cuenta."
                    : cuenta.Length > 60 ? "La cuenta excede 60 caracteres."
                    : area.Length == 0 ? "No se pudo identificar el área."
                    : area.Length > 150 ? "El nombre del área excede 150 caracteres."
                    : string.IsNullOrWhiteSpace(clave) ? "Falta el número de usuario o contraseña."
                    : clave != clave.Trim() ? "El número de usuario contiene espacios al inicio o al final."
                    : clave.Length > 20 ? "El número de empleado excede 20 caracteres."
                    : deshabilitado is not ("" or "no" or "false" or "0" or "si" or "true" or "1") ? "Valor de Deshabilitado no reconocido."
                    : "";
                if (nombre.Length == 0) nombre = cuenta;
                if (nombre.Length > 150) error = "El nombre excede 150 caracteres.";
                filas.Add(new FilaWifiExcel(numero, cuenta, area, nombre, clave,
                    deshabilitado is "si" or "true" or "1" ? "Inactivo" : "Activo", estadoOrigen, enUso, error));
            }
            if (filas.Count == 0) throw new InvalidDataException("El archivo no contiene cuentas.");
            return filas;
        }

        private static string Normalizar(string valor)
        {
            var descompuesto = (valor ?? "").Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
            return new string(descompuesto.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray())
                .Normalize(NormalizationForm.FormC);
        }
    }

    public sealed record FilaWifiExcel(int Fila, string Cuenta, string AreaOrigen, string Nombre, string NumeroUsuario, string Estado,
        string EstadoOrigen, bool EnUso, string Error);

    public sealed class OpcionesImportacionWifi
    {
        public HashSet<int>? FilasSeleccionadas { get; set; }
        public bool CorregirExistentes { get; set; }
    }
}
