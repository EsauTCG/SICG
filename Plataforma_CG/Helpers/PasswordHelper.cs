using System.Security.Cryptography;
using System.Text;

namespace Plataforma_CG.Helpers
{
    public static class PasswordHelper
    {
        private const int SaltSize = 16;      // 128 bits
        private const int KeySize = 32;       // 256 bits
        private const int Iterations = 150_000;
        private const char Separador = '.';

        // Crea el hash seguro para contraseñas nuevas.
        public static string Hash(string password)
        {
            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            var key = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, KeySize);

            // Formato: PBKDF2.iteraciones.saltBase64.keyBase64
            return string.Join(Separador,
                "PBKDF2", Iterations,
                Convert.ToBase64String(salt),
                Convert.ToBase64String(key));
        }

        // Verifica. Soporta el formato nuevo (PBKDF2) y el viejo (SHA-256 sin sal).
        // 'necesitaRehash' indica que la contraseña está en el formato viejo y conviene reescribirla.
        public static bool Verify(string password, string hashGuardado, out bool necesitaRehash)
        {
            necesitaRehash = false;
            if (string.IsNullOrEmpty(hashGuardado)) return false;

            if (hashGuardado.StartsWith("PBKDF2" + Separador))
            {
                var partes = hashGuardado.Split(Separador);
                if (partes.Length != 4) return false;

                var iteraciones = int.Parse(partes[1]);
                var salt = Convert.FromBase64String(partes[2]);
                var keyEsperada = Convert.FromBase64String(partes[3]);

                var key = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password), salt, iteraciones, HashAlgorithmName.SHA256, keyEsperada.Length);

                return CryptographicOperations.FixedTimeEquals(key, keyEsperada);
            }

            // Formato viejo: SHA-256 sin sal, en Base64 (como tu login actual).
            using var sha = SHA256.Create();
            var hashViejo = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(password)));
            bool ok = CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(hashViejo), Encoding.UTF8.GetBytes(hashGuardado));

            necesitaRehash = ok; // si entró con el formato viejo, lo migramos al nuevo
            return ok;
        }
    }
}