using HotChocolate;
using HotChocolate.Authorization;
using Microsoft.AspNetCore.Http;
using RmsErp.Api.Data;
using RmsErp.Api.Services;

namespace RmsErp.Api.Mutations.Sistema
{
    [ExtendObjectType("Mutation")]
    public class PerfilMutation
    {
        private const int TamanoMaximo = 100_000; // la foto que entrega Google es de 96 px (unos 5 KB)
        private static readonly string[] Dominios = { "googleusercontent.com", "ggpht.com" };
        private static readonly string[] Formatos = { "image/jpeg", "image/png", "image/webp", "image/gif" };

        /// <summary>
        /// Descarga la foto de perfil de Google del usuario actual y guarda la copia en Usuario.AvatarUrl
        /// (data:image/...;base64). No se guarda la dirección porque deja de servir con el tiempo: Google
        /// termina entregando una silueta genérica. Devuelve la copia para mostrarla de inmediato.
        /// Solo acepta direcciones de fotos de Google por HTTPS.
        /// </summary>
        [Authorize]
        public async Task<string> GuardarMiFoto(
            string url,
            [Service] ApplicationDbContext db,
            [Service] IHttpContextAccessor http,
            [Service] IHttpClientFactory clientes)
        {
            var usuarioId = ProyectoAcceso.Contexto(http).usuarioId;
            if (usuarioId == Guid.Empty) throw new GraphQLException("Usuario no autenticado.");

            url = (url ?? "").Trim();
            // Las fotos de cuentas de Google Workspace pueden tener direcciones muy largas (más de 1.000 caracteres)
            if (url.Length > 4000)
                throw new GraphQLException($"La dirección de la foto es demasiado larga ({url.Length} caracteres).");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort)
                throw new GraphQLException("La foto debe ser una dirección https válida.");

            // El servidor hace la descarga: solo desde los dominios donde Google sirve las fotos de perfil
            var host = uri.IdnHost.ToLowerInvariant();
            if (!Dominios.Any(d => host == d || host.EndsWith("." + d)))
                throw new GraphQLException($"La foto debe ser una imagen de la cuenta de Google (se recibió {host}).");

            var usuario = await db.Usuarios.FindAsync(usuarioId)
                ?? throw new GraphQLException("Usuario no encontrado.");

            var copia = await DescargarAsync(clientes.CreateClient("fotos"), uri);
            if (usuario.AvatarUrl != copia)
            {
                usuario.AvatarUrl = copia;
                await db.SaveChangesAsync();
            }
            return copia;
        }

        /// <summary>Nombre anterior: lo siguen llamando los equipos que aún tienen la versión previa del front.</summary>
        [Authorize]
        public async Task<bool> ActualizarMiFoto(
            string url,
            [Service] ApplicationDbContext db,
            [Service] IHttpContextAccessor http,
            [Service] IHttpClientFactory clientes)
        {
            await GuardarMiFoto(url, db, http, clientes);
            return true;
        }

        private static async Task<string> DescargarAsync(HttpClient cliente, Uri uri)
        {
            try
            {
                using var respuesta = await cliente.GetAsync(uri);
                var tipo = respuesta.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (!respuesta.IsSuccessStatusCode || tipo == null || !Formatos.Contains(tipo))
                    throw new GraphQLException($"Google no entregó la foto (respuesta {(int)respuesta.StatusCode}).");

                var bytes = await respuesta.Content.ReadAsByteArrayAsync();
                if (bytes.Length == 0) throw new GraphQLException("Google entregó una foto vacía.");
                return $"data:{tipo};base64,{Convert.ToBase64String(bytes)}";
            }
            // Sin conexión, tiempo agotado o imagen por encima de TamanoMaximo (límite del cliente "fotos")
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                throw new GraphQLException("No se pudo descargar la foto de Google.");
            }
        }

        /// <summary>Cliente "fotos": respuesta rápida, tamaño limitado y sin seguir redirecciones a otros sitios.</summary>
        internal static void RegistrarCliente(IServiceCollection servicios) =>
            servicios.AddHttpClient("fotos", c =>
            {
                c.Timeout = TimeSpan.FromSeconds(10);
                c.MaxResponseContentBufferSize = TamanoMaximo;
            }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    }
}
