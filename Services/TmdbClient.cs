using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.EnhancedFin.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EnhancedFin.Services
{
    /// <summary>
    /// Fabrique des `HttpClient` sortants (TMDB, MDBList, Seerr), statiques et partagés.
    ///
    /// Un client statique évite d'épuiser les sockets, mais garde ses connexions
    /// **indéfiniment** : un changement d'IP (Seerr déplacé, DNS de TMDB) ne serait
    /// jamais vu. `PooledConnectionLifetime` les renouvelle toutes les cinq minutes —
    /// l'alternative recommandée à `IHttpClientFactory` pour des clients statiques.
    /// </summary>
    /// <summary>
    /// Résultat d'un test de clé depuis la page de réglages : jamais la clé elle-même,
    /// seulement si elle marche et pourquoi. camelCase : voir `ListResponse`.
    /// </summary>
    public record ServiceCheck(bool ok, string message);

    internal static class OutboundHttp
    {
        public static HttpClient client(TimeSpan timeout, long max_response_bytes = int.MaxValue) =>
            new(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.All,
            })
            {
                Timeout = timeout,
                MaxResponseContentBufferSize = max_response_bytes,
            };
    }

    public record TmdbGenre(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("name")] string? Name = null);

    /// <summary>Un membre du casting, dans l'ordre d'affiche de TMDB.</summary>
    public record TmdbCastMember(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("character")] string? Character,
        [property: JsonPropertyName("profile_path")] string? ProfilePath,
        [property: JsonPropertyName("order")] int Order);

    public record TmdbCredits(
        [property: JsonPropertyName("cast")] List<TmdbCastMember>? Cast,
        // L'équipe technique : n'y sert que le poste `Director`, voir `TmdbItem.Directors`.
        [property: JsonPropertyName("crew")] List<TmdbCredit>? Crew = null);

    /// <summary>Un créateur de série, tel que TMDB le liste dans `created_by`.</summary>
    public record TmdbCreator(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("name")] string? Name);

    /// <summary>Un rôle tenu au fil d'une série.</summary>
    public record TmdbAggregateRole(
        [property: JsonPropertyName("character")] string? Character);

    /// <summary>
    /// Membre du casting d'une série.
    ///
    /// Forme distincte du casting de film : un acteur peut tenir plusieurs rôles
    /// au fil des saisons, d'où `roles` au lieu d'un `character` unique.
    /// </summary>
    public record TmdbAggregateCastMember(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("profile_path")] string? ProfilePath,
        [property: JsonPropertyName("order")] int Order,
        [property: JsonPropertyName("roles")] List<TmdbAggregateRole>? Roles);

    public record TmdbAggregateCredits(
        [property: JsonPropertyName("cast")] List<TmdbAggregateCastMember>? Cast);

    public record TmdbItem(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("original_title")] string? OriginalTitle,
        [property: JsonPropertyName("original_name")] string? OriginalName,
        [property: JsonPropertyName("overview")] string? Overview,
        [property: JsonPropertyName("poster_path")] string? PosterPath,
        [property: JsonPropertyName("backdrop_path")] string? BackdropPath,
        [property: JsonPropertyName("release_date")] string? ReleaseDate,
        [property: JsonPropertyName("first_air_date")] string? FirstAirDate,
        [property: JsonPropertyName("genres")] List<TmdbGenre>? Genres,
        [property: JsonPropertyName("genre_ids")] List<int>? GenreIds,
        [property: JsonPropertyName("images")] TmdbImages? Images = null,
        // Sert à classer films et séries ensemble : chaque liste TMDB est triée
        // par popularité, mais rien ne les ordonne entre elles.
        [property: JsonPropertyName("popularity")] double? Popularity = null,
        [property: JsonPropertyName("vote_average")] double? VoteAverage = null,
        [property: JsonPropertyName("credits")] TmdbCredits? Credits = null,
        // Les séries n'ont presque jamais de `credits` exploitable : leur casting
        // vit dans `aggregate_credits`, agrégé sur toutes les saisons.
        [property: JsonPropertyName("aggregate_credits")] TmdbAggregateCredits? AggregateCredits = null,
        [property: JsonPropertyName("vote_count")] int? VoteCount = null,
        // Renseigné par les seules listes mixtes — `/trending/all/week` rend films,
        // séries **et** personnes dans le même tableau. Nul partout ailleurs, le type
        // étant alors connu de l'appelant.
        [property: JsonPropertyName("media_type")] string? MediaType = null,
        [property: JsonPropertyName("created_by")] List<TmdbCreator>? CreatedBy = null,
        // Fiche détaillée seulement (`get_item`).
        [property: JsonPropertyName("original_language")] string? OriginalLanguage = null,
        [property: JsonPropertyName("external_ids")] TmdbExternalIds? ExternalIds = null)
    {
        /// <summary>
        /// Logo à retenir, par ordre de préférence : langue du serveur dans son pays,
        /// anglais, sans langue, langue du serveur d'un autre pays, puis le premier venu.
        /// Une variante d'un autre pays porte souvent un titre local (un logo `fr-CA` :
        /// « La note américaine » pour Killers of the Flower Moon, quand la France garde
        /// le titre original) : l'anglais passe donc avant elle. Un logo, même d'un autre
        /// pays, vaut mieux que pas de logo — la fiche retomberait sinon sur le titre en
        /// texte. TMDB trie par note : `Find` rend le mieux noté de chaque catégorie.
        ///
        /// Parametres :
        /// - language (string) : langue des métadonnées du serveur (`fr-FR`, `en`…)
        ///
        /// Output :
        /// - path (string?) : chemin TMDB du logo, null s'il n'y en a aucun
        /// </summary>
        public string? logo_path(string language)
        {
            var logos = Images?.Logos;
            if (logos is null || logos.Count == 0) return null;

            var parts = language.Split('-');
            var lang = parts[0];
            var country = parts.Length > 1 ? parts[1] : null;
            bool same_lang(TmdbImage l) => string.Equals(l.Language, lang, StringComparison.OrdinalIgnoreCase);
            bool other_country(TmdbImage l) => country is not null && l.Country is not null
                && !string.Equals(l.Country, country, StringComparison.OrdinalIgnoreCase);

            return logos.Find(l => same_lang(l) && !other_country(l))?.FilePath
                ?? logos.Find(l => l.Language == "en")?.FilePath
                ?? logos.Find(l => l.Language is null)?.FilePath
                ?? logos.Find(same_lang)?.FilePath
                ?? logos[0].FilePath;
        }

        /// <summary>Titre affichable : TMDB le nomme `title` pour un film, `name` pour une série.</summary>
        public string DisplayTitle => Title ?? Name ?? "Sans titre";

        /// <summary>Date de sortie, quel que soit le type.</summary>
        public string? Date => ReleaseDate ?? FirstAirDate;

        public int? Year =>
            Date is { Length: >= 4 } d && int.TryParse(d[..4], out var y) ? y : null;

        /// <summary>
        /// Qui signe l'œuvre : la réalisation d'un film, les créateurs d'une série.
        ///
        /// Une série n'a pas de réalisateur mais un par épisode ; `created_by` est ce
        /// que TMDB met en avant à la place. Les deux ne peuvent pas coexister : un
        /// film n'a pas de `created_by`, une série n'a pas de `credits` (voir
        /// `get_item`, qui demande `aggregate_credits` pour elle).
        /// </summary>
        public List<string> Directors =>
            (CreatedBy?.Select(c => c.Name)
                ?? Credits?.Crew?.Where(c => c.Job == "Director").Select(c => c.Name)
                ?? Enumerable.Empty<string?>())
            .OfType<string>()
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Une image TMDB. `iso_639_1` vaut null pour une image sans texte, donc
    /// utilisable quelle que soit la langue. `iso_3166_1` distingue les variantes
    /// d'une même langue : un logo `fr` + `CA` porte le titre québécois.
    /// </summary>
    public record TmdbImage(
        [property: JsonPropertyName("file_path")] string? FilePath,
        [property: JsonPropertyName("iso_639_1")] string? Language,
        [property: JsonPropertyName("iso_3166_1")] string? Country = null);

    public record TmdbImages(
        [property: JsonPropertyName("logos")] List<TmdbImage>? Logos);

    /// <summary>
    /// Un crédit de filmographie, acteur ou équipe technique confondus.
    ///
    /// TMDB sert les deux dans la même forme, à un champ près : `character` pour un
    /// rôle joué, `job` pour un poste occupé.
    /// </summary>
    public record TmdbCredit(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("media_type")] string? MediaType,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("release_date")] string? ReleaseDate,
        [property: JsonPropertyName("first_air_date")] string? FirstAirDate,
        [property: JsonPropertyName("poster_path")] string? PosterPath,
        [property: JsonPropertyName("character")] string? Character,
        [property: JsonPropertyName("job")] string? Job,
        [property: JsonPropertyName("popularity")] double? Popularity)
    {
        public string DisplayTitle => Title ?? Name ?? "Sans titre";

        public string? Date => ReleaseDate ?? FirstAirDate;

        public int? Year =>
            Date is { Length: >= 4 } d && int.TryParse(d[..4], out var y) ? y : null;

        /// <summary>Ce qu'on affiche sous l'affiche : le rôle joué, ou le poste.</summary>
        public string? Role => string.IsNullOrWhiteSpace(Character) ? Job : Character;
    }

    public record TmdbCombinedCredits(
        [property: JsonPropertyName("cast")] List<TmdbCredit>? Cast,
        [property: JsonPropertyName("crew")] List<TmdbCredit>? Crew);

    public record TmdbPerson(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("biography")] string? Biography,
        [property: JsonPropertyName("birthday")] string? Birthday,
        [property: JsonPropertyName("deathday")] string? Deathday,
        [property: JsonPropertyName("place_of_birth")] string? PlaceOfBirth,
        [property: JsonPropertyName("profile_path")] string? ProfilePath,
        [property: JsonPropertyName("combined_credits")] TmdbCombinedCredits? CombinedCredits);

    public record TmdbSearchResponse(
        [property: JsonPropertyName("results")] List<TmdbItem>? Results);

    public record TmdbExternalIds(
        [property: JsonPropertyName("imdb_id")] string? ImdbId);

    public record TmdbEpisode(
        [property: JsonPropertyName("episode_number")] int EpisodeNumber,
        [property: JsonPropertyName("season_number")] int SeasonNumber,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("air_date")] string? AirDate,
        // Liste d'épisodes de la fiche ; le calendrier n'en lit que les dates.
        [property: JsonPropertyName("overview")] string? Overview = null,
        [property: JsonPropertyName("still_path")] string? StillPath = null,
        [property: JsonPropertyName("runtime")] int? Runtime = null)
    {
        /// <summary>
        /// Épisode déjà diffusé : date TMDB passée ou du jour (UTC). Sans date (« à
        /// annoncer ») : pas encore.
        /// </summary>
        public bool HasAired => !string.IsNullOrWhiteSpace(AirDate)
            && string.CompareOrdinal(AirDate, DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) <= 0;
    }

    public record TmdbSeason(
        [property: JsonPropertyName("episodes")] List<TmdbEpisode>? Episodes,
        [property: JsonPropertyName("name")] string? Name = null);

    public record TmdbSeasonRef(
        [property: JsonPropertyName("season_number")] int SeasonNumber,
        [property: JsonPropertyName("name")] string? Name = null,
        [property: JsonPropertyName("episode_count")] int? EpisodeCount = null,
        [property: JsonPropertyName("poster_path")] string? PosterPath = null,
        // Date du premier épisode de la saison (`AAAA-MM-JJ`), absente si non annoncée.
        [property: JsonPropertyName("air_date")] string? AirDate = null)
    {
        /// <summary>Saison commencée : premier épisode daté d'aujourd'hui ou avant (UTC).</summary>
        public bool HasStarted => !string.IsNullOrWhiteSpace(AirDate)
            && string.CompareOrdinal(AirDate, DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) <= 0;

        /// <summary>Année du premier épisode, si la date est connue.</summary>
        public int? Year => AirDate is { Length: >= 4 } date
            && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            ? year : null;
    }

    public record TmdbTvDetail(
        [property: JsonPropertyName("seasons")] List<TmdbSeasonRef>? Seasons,
        // Prochain épisode annoncé : sa saison est celle en cours de diffusion.
        [property: JsonPropertyName("next_episode_to_air")] TmdbEpisode? NextEpisodeToAir = null,
        // État de la série : « Returning Series », « Ended », « Canceled »…
        [property: JsonPropertyName("status")] string? Status = null)
    {
        /// <summary>
        /// État de la série réduit à ce que le client affiche : « airing » (Returning Series,
        /// In Production), « ended » (Ended, Canceled), null sinon (Planned, Pilot, inconnu).
        /// </summary>
        public string? SimpleStatus => Status switch
        {
            "Returning Series" or "In Production" => "airing",
            "Ended" or "Canceled" => "ended",
            _ => null,
        };
    }

    /// <summary>
    /// Accès à l'API TMDB.
    ///
    /// Reprend deux leçons du plugin actuel :
    /// - un HttpClient **statique partagé** : en créer un par appel laissait des sockets
    ///   en TIME_WAIT (~2 min sous Linux) et finissait en « Resource temporarily
    ///   unavailable » dès que les tâches de fond sollicitaient TMDB ;
    /// - un **repli sur l'anglais** quand la fiche française renvoie un titre non latin
    ///   (fréquent sur les animes, dont le titre FR retombe sur le japonais).
    ///
    /// Différence avec l'existant : il n'y a plus de table `tmdb_enrich_cache`.
    /// La table `media` **est** le cache persistant, avec sa colonne `refreshed_at`.
    /// Le cache mémoire ci-dessous ne sert qu'aux recherches, qui ne correspondent
    /// à aucun média unique et n'ont donc pas leur place en base.
    /// </summary>
    public class TmdbClient
    {
        private const string BaseUrl = "https://api.themoviedb.org/3";
        private const string ImageBase = "https://image.tmdb.org/t/p/w500";

        /// <summary>
        /// Plafond de lecture d'une réponse TMDB.
        ///
        /// La plus grosse réponse légitime est une filmographie complète, de l'ordre
        /// de quelques centaines de kilo-octets. Sans plafond, `GetAsync` bufférise
        /// tout ce qui arrive : une réponse anormale suffirait à faire enfler la
        /// mémoire d'un petit serveur.
        /// Au-delà, la lecture lève — et `fetch` renvoie `null`, comme pour toute
        /// autre panne réseau.
        /// </summary>
        private const long MaxResponseBytes = 8L * 1024 * 1024;

        private static readonly HttpClient _client = OutboundHttp.client(TimeSpan.FromSeconds(10), MaxResponseBytes);

        // Recherches uniquement, TTL court : le catalogue TMDB bouge peu mais les
        // requêtes sont nombreuses et éphémères.
        //
        // `MemoryCache` et non `ConcurrentDictionary` : la clé dérive du texte saisi,
        // donc d'une entrée utilisateur. Un dictionnaire qui ne purge jamais grossit
        // d'une entrée par recherche distincte et n'a aucune borne — c'est la mémoire
        // du serveur qui finit par payer. `SizeLimit` fait évincer les
        // entrées les plus anciennes au-delà du plafond.
        private const int CacheEntries = 500;

        private static readonly MemoryCache _cache =
            new(new MemoryCacheOptions { SizeLimit = CacheEntries });

        private static readonly TimeSpan _search_ttl = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Durée pendant laquelle un média introuvable sur TMDB le reste.
        ///
        /// Courte : une fiche peut apparaître au catalogue. Assez longue pour qu'une
        /// boucle de `PUT` sur une clé inexistante n'émette pas un appel sortant par
        /// tentative.
        /// </summary>
        private static readonly TimeSpan _miss_ttl = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Durée de vie d'une fiche média au cache : juste de quoi éviter deux appels pour
        /// la même action. Le référentiel `media` reste le vrai cache persistant.
        /// </summary>
        private static readonly TimeSpan _item_ttl = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Durée de vie d'une fiche personne au cache.
        ///
        /// Longue à dessein : une filmographie ne bouge pas dans la journée, et
        /// c'est la seule route du plugin qui expose directement un identifiant
        /// choisi par l'appelant à un appel sortant. Sans cache, une boucle sur les
        /// identifiants se traduisait en autant d'appels à TMDB — et un 429 sur la
        /// clé ne casse pas que `/person` : `fetch` renvoie alors `null` pour la
        /// recherche, l'enrichissement et la tâche d'entretien, pour tout le monde.
        /// </summary>
        private static readonly TimeSpan _person_ttl = TimeSpan.FromHours(12);

        /// <summary>
        /// Durée de vie d'une saison au cache.
        ///
        /// Plus courte que `_person_ttl` : le calendrier lit les mêmes saisons, et un
        /// épisode fraîchement annoncé ne doit pas mettre une demi-journée à y
        /// apparaître. Assez longue pour qu'ouvrir une fiche puis la liste de ses
        /// épisodes ne reparte pas vers TMDB.
        /// </summary>
        private static readonly TimeSpan _season_ttl = TimeSpan.FromHours(6);

        /// <summary>
        /// Durée de vie d'une page de tendances.
        ///
        /// Le classement TMDB est hebdomadaire : une heure est largement en deçà de sa
        /// fréquence de changement. Surtout, cette liste est **la même pour tous les
        /// utilisateurs** — c'est le brut TMDB qui est mis en cache, l'état personnel
        /// (note, watchlist, bibliothèque) étant ajouté après, par appelant.
        /// </summary>
        private static readonly TimeSpan _trending_ttl = TimeSpan.FromHours(1);

        private readonly IServerConfigurationManager _config;
        private readonly ILogger<TmdbClient> _logger;

        public TmdbClient(IServerConfigurationManager config, ILogger<TmdbClient> logger)
        {
            _config = config;
            _logger = logger;
        }

        /// <summary>
        /// Langue des métadonnées réglée dans Jellyfin (tableau de bord → Général), au format
        /// TMDB : `fr` + `FR` → `fr-FR`. Relue à chaque appel, sans redémarrage ; mais les
        /// réponses déjà en cache et les fiches déjà en base restent dans l'ancienne langue
        /// jusqu'à leur rafraîchissement. Sans réglage, `en-US`.
        ///
        /// Output :
        /// - language (string) : langue au format `langue-PAYS`
        /// </summary>
        public string MetadataLanguage
        {
            get
            {
                var language = _config.Configuration.PreferredMetadataLanguage;
                if (string.IsNullOrWhiteSpace(language)) return "en-US";

                var country = _config.Configuration.MetadataCountryCode;
                return string.IsNullOrWhiteSpace(country) ? language : $"{language}-{country.ToUpperInvariant()}";
            }
        }

        /// <summary>Langue des métadonnées du serveur sans le pays (`fr-FR` → `fr`).</summary>
        private string MetadataLanguageCode => MetadataLanguage.Split('-')[0];

        /// <summary>
        /// Serveur réglé en anglais : les replis `en-US` redemanderaient la même chose.
        /// </summary>
        private bool IsEnglishServer => string.Equals(MetadataLanguageCode, "en", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// URL complète d'une image TMDB.
        ///
        /// ⚠️ Un logo peut être un **SVG**, que les clients affichent mal (logo vide
        /// dans l'en-tête sur iOS). TMDB sert la
        /// même image rastérisée si l'on demande `.png` à la place (vérifié : 200,
        /// `image/png`). Voir aussi `Db.fix_svg_logos` pour les fiches déjà en base.
        ///
        /// Parametres :
        /// - path (string | null) : chemin TMDB, `/abc.jpg`
        ///
        /// Output :
        /// - url (string | null) : URL complète, null sans chemin
        /// </summary>
        public static string? image_url(string? path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            var raster = path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
                ? path[..^4] + ".png"
                : path;
            return ImageBase + raster;
        }

        /// <summary>
        /// Recherche des médias par titre.
        ///
        /// Parametres :
        /// - query (string) : texte saisi
        /// - media_type (string) : 'movie' ou 'tv'
        ///
        /// Output :
        /// - results (List&lt;TmdbItem&gt;) : candidats, liste vide si aucun ou en cas d'échec
        /// </summary>
        public async Task<List<TmdbItem>> search(string query, string media_type)
        {
            if (string.IsNullOrWhiteSpace(query)) return new List<TmdbItem>();

            var cache_key = $"search|{media_type}|{query.Trim().ToLowerInvariant()}";
            if (_cache.TryGetValue(cache_key, out List<TmdbItem>? hit) && hit is not null) return hit;

            var encoded = WebUtility.UrlEncode(query.Trim());
            var res = await fetch<TmdbSearchResponse>(
                $"/search/{media_type}", $"&query={encoded}&include_adult=false&page=1");

            var results = res?.Results ?? new List<TmdbItem>();

            // Seuls les résultats non vides sont retenus : mettre en cache les échecs
            // et les recherches sans réponse remplirait le cache de bruit fabriqué
            // depuis l'extérieur, en évinçant les entrées utiles.
            if (results.Count > 0) put(cache_key, results);

            return results;
        }

        /// <summary>
        /// Une page des tendances de la semaine, films et séries mélangés.
        ///
        /// `/trending/all/week` plutôt que `/trending/movie` puis `/trending/tv` : un
        /// seul aller-retour, et surtout un classement **commun** aux deux types. Deux
        /// listes séparées ne s'ordonnent pas entre elles — c'est le piège déjà
        /// rencontré sur `/search`, où les séries se retrouvaient derrière tous les
        /// films. TMDB y joint `genre_ids`, ce qui rend le filtre « animés »
        /// calculable sans requête de plus.
        ///
        /// Les personnes, que cette route rend aussi, sont écartées par l'appelant :
        /// ici on ne fait que rapporter ce que TMDB renvoie.
        ///
        /// Parametres :
        /// - page (int) : numéro de page TMDB, à partir de 1
        ///
        /// Output :
        /// - results (List&lt;TmdbItem&gt;) : items de la page, liste vide en cas d'échec
        /// </summary>
        public async Task<List<TmdbItem>> trending(int page)
        {
            var cache_key = $"trending|week|{page}";
            if (_cache.TryGetValue(cache_key, out List<TmdbItem>? hit) && hit is not null) return hit;

            var res = await fetch<TmdbSearchResponse>("/trending/all/week", $"&page={page}");
            var results = res?.Results ?? new List<TmdbItem>();

            // Comme pour la recherche : une page vide n'est pas mise en cache, sans quoi
            // un incident réseau figerait une liste vide pendant une heure.
            if (results.Count > 0) put(cache_key, results, _trending_ttl);

            return results;
        }

        /// <summary>
        /// Fiche détaillée d'un média, avec repli sur l'anglais si le titre français
        /// revient dans un alphabet non latin.
        ///
        /// Parametres :
        /// - media_type (string) : 'movie' ou 'tv'
        /// - tmdb_id (int) : identifiant TMDB
        ///
        /// Output :
        /// - item (TmdbItem | null) : fiche, null si introuvable
        /// </summary>
        public async Task<TmdbItem?> get_item(string media_type, int tmdb_id, CancellationToken cancellation = default)
        {
            // `append_to_response` évite un second aller-retour : les logos arrivent
            // avec la fiche. `include_image_language` est indispensable — sans lui
            // TMDB ne renvoie que les images de la langue demandée, et les logos
            // sans texte (iso_639_1 = null) seraient exclus. Il attend des codes ISO 639-1
            // seuls (`fr`, pas `fr-FR`) : le pays se départage ensuite dans `logo_path`.
            // Un seul aller-retour rapporte logo, casting et note.
            // Le bloc de casting diffère selon le type : `credits` pour un film,
            // `aggregate_credits` pour une série, dont le `credits` est presque
            // toujours vide.
            var credits_block = media_type == "tv" ? "aggregate_credits" : "credits";
            // `external_ids` : l'identifiant IMDb, que TMDB ne donne en tête de fiche que
            // pour un film.
            var with_images =
                $"&append_to_response=images,{credits_block},external_ids&include_image_language={MetadataLanguageCode},en,null";

            // Fiche gardée quelques minutes : suivre un film la demandait deux fois de
            // suite (entrée au référentiel, puis date de sortie).
            var cache_key = $"item|{media_type}|{tmdb_id}";
            if (_cache.TryGetValue(cache_key, out TmdbItem? hit) && hit is not null) return hit;

            // Une absence est mise en cache elle aussi : sans ça, chaque `PUT` sur une
            // clé inexistante repartait vers TMDB.
            var miss_key = $"miss|{media_type}|{tmdb_id}";
            if (_cache.TryGetValue(miss_key, out _)) return null;

            var (item, not_found) = await fetch_result<TmdbItem>($"/{media_type}/{tmdb_id}", with_images, cancellation: cancellation);
            if (item is null)
            {
                if (not_found) put(miss_key, "", _miss_ttl);
                return null;
            }

            if (!IsEnglishServer && is_non_latin(item.DisplayTitle))
            {
                var en = (await fetch_result<TmdbItem>($"/{media_type}/{tmdb_id}", with_images, "en-US", cancellation)).Value;
                if (en is not null && !is_non_latin(en.DisplayTitle)) item = en;
            }

            put(cache_key, item, _item_ttl);
            return item;
        }

        /// <summary>
        /// Dates de diffusion de tous les épisodes d'une série.
        ///
        /// Alimente la table `release`, qui sert le calendrier des sorties.
        ///
        /// Parametres :
        /// - tmdb_id (int) : identifiant TMDB de la série
        ///
        /// Output :
        /// - episodes (List&lt;TmdbEpisode&gt;) : épisodes de toutes les saisons, hors saison 0 (specials)
        /// </summary>
        public async Task<List<TmdbEpisode>> get_episodes(int tmdb_id, CancellationToken cancellation = default)
        {
            // En parallèle : une saison par appel, et une longue série en compte des
            // dizaines. `WhenAll` garde l'ordre des saisons.
            var seasons = await get_seasons(tmdb_id, cancellation);
            var data = await Task.WhenAll(seasons.Select(s => get_season(tmdb_id, s.SeasonNumber, cancellation)));

            return data.Where(d => d?.Episodes is not null).SelectMany(d => d!.Episodes!).ToList();
        }

        /// <summary>
        /// Saisons d'une série, dans l'ordre.
        ///
        /// Saison 0 exclue : ce sont les épisodes spéciaux, hors calendrier des sorties
        /// comme hors de la liste d'épisodes d'une fiche.
        ///
        /// Parametres :
        /// - tmdb_id (int) : identifiant TMDB de la série
        ///
        /// Output :
        /// - seasons (List&lt;TmdbSeasonRef&gt;) : saisons, liste vide si inconnue
        /// </summary>
        public async Task<List<TmdbSeasonRef>> get_seasons(int tmdb_id, CancellationToken cancellation = default)
        {
            var cache_key = $"seasons|{tmdb_id}";
            if (_cache.TryGetValue(cache_key, out List<TmdbSeasonRef>? hit) && hit is not null) return hit;

            var (detail, not_found) = await fetch_result<TmdbTvDetail>($"/tv/{tmdb_id}", cancellation: cancellation);
            if (detail is null && !not_found) return new List<TmdbSeasonRef>();
            // Saison du prochain épisode (0 = aucun annoncé), lue par `get_airing_season`.
            put($"airing|{tmdb_id}", detail?.NextEpisodeToAir?.SeasonNumber ?? 0, _season_ttl);
            // État de la série (« » = inconnu), lu par `get_series_status`.
            put($"status|{tmdb_id}", detail?.SimpleStatus ?? "", _season_ttl);

            var seasons = (detail?.Seasons ?? new List<TmdbSeasonRef>())
                .Where(s => s.SeasonNumber > 0)
                .OrderBy(s => s.SeasonNumber)
                .ToList();

            // Une liste vide passe par le TTL court des absences : une série annoncée
            // peut recevoir sa première saison dans la journée.
            put(cache_key, seasons, seasons.Count > 0 ? _season_ttl : _miss_ttl);
            return seasons;
        }

        /// <summary>
        /// Saison du prochain épisode annoncé, rangée avec les saisons par `get_seasons`.
        ///
        /// Parametres :
        /// - tmdb_id (int) : identifiant TMDB de la série
        ///
        /// Output :
        /// - season (int | null) : numéro de saison, null si aucun épisode n'est annoncé
        /// </summary>
        public async Task<int?> get_airing_season(int tmdb_id, CancellationToken cancellation = default)
        {
            var season = await series_fact<int>("airing", tmdb_id, cancellation);
            return season > 0 ? season : null;
        }

        /// <summary>
        /// État de la série, rangé avec les saisons par `get_seasons` (aucun appel TMDB de
        /// plus quand les saisons sont en cache).
        ///
        /// Parametres :
        /// - tmdb_id (int) : identifiant TMDB de la série
        ///
        /// Output :
        /// - status (string | null) : « airing » ou « ended », null si TMDB ne le dit pas
        /// </summary>
        public async Task<string?> get_series_status(int tmdb_id, CancellationToken cancellation = default)
        {
            var status = await series_fact<string>("status", tmdb_id, cancellation);
            return string.IsNullOrEmpty(status) ? null : status;
        }

        /// <summary>
        /// Valeur de la fiche série rangée à côté des saisons par `get_seasons`.
        ///
        /// Parametres :
        /// - name (string) : préfixe de la clé de cache (`airing`, `status`)
        /// - tmdb_id (int) : identifiant TMDB de la série
        ///
        /// Output :
        /// - value (T | default) : la valeur, default si TMDB n'a pas répondu
        /// </summary>
        private async Task<T?> series_fact<T>(string name, int tmdb_id, CancellationToken cancellation)
        {
            var key = $"{name}|{tmdb_id}";
            if (!_cache.TryGetValue(key, out T? value))
            {
                // Saisons en cache mais pas cette valeur (expirée à part) : on relit la série.
                _cache.Remove($"seasons|{tmdb_id}");
                await get_seasons(tmdb_id, cancellation);
                _cache.TryGetValue(key, out value);
            }
            return value;
        }

        /// <summary>
        /// Titre et synopsis anglais des épisodes que TMDB n'a pas traduits : sans traduction,
        /// il rend « Épisode 22 » et un synopsis vide (vécu sur les animés récents). Un seul
        /// appel de plus par saison, seulement s'il manque quelque chose.
        ///
        /// Parametres :
        /// - tmdb_id (int) : identifiant TMDB de la série
        /// - season_number (int) : numéro de saison
        /// - season (TmdbSeason) : la saison dans la langue du serveur
        ///
        /// Output :
        /// - season (TmdbSeason) : la saison, complétée en anglais là où la traduction manque
        /// </summary>
        private async Task<TmdbSeason> with_english_episodes(int tmdb_id, int season_number, TmdbSeason season, CancellationToken cancellation)
        {
            if (IsEnglishServer) return season;

            var episodes = season.Episodes ?? new List<TmdbEpisode>();
            if (!episodes.Any(e => is_generic_episode_name(e.Name) || string.IsNullOrWhiteSpace(e.Overview))) return season;

            var english = (await fetch_result<TmdbSeason>($"/tv/{tmdb_id}/season/{season_number}", lang: "en-US", cancellation: cancellation)).Value;
            if (english?.Episodes is null) return season;

            var by_number = english.Episodes
                .GroupBy(e => e.EpisodeNumber)
                .ToDictionary(g => g.Key, g => g.First());

            return season with
            {
                Episodes = episodes.Select(e => by_number.TryGetValue(e.EpisodeNumber, out var en)
                    ? e with
                    {
                        Name = is_generic_episode_name(e.Name) && !is_generic_episode_name(en.Name) ? en.Name : e.Name,
                        Overview = string.IsNullOrWhiteSpace(e.Overview) ? en.Overview : e.Overview,
                    }
                    : e).ToList(),
            };
        }

        /// <summary>
        /// Titre vide ou de remplissage (« Épisode 22 », « Episode 22 »). Français et anglais
        /// seulement : dans une autre langue de métadonnées, un titre de remplissage passe.
        /// </summary>
        private static bool is_generic_episode_name(string? name) =>
            string.IsNullOrWhiteSpace(name)
            || Regex.IsMatch(name.Trim(), @"^(Épisode|Episode)\s*\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// Épisodes d'une saison : nom, synopsis, image, date, durée.
        ///
        /// Parametres :
        /// - tmdb_id (int) : identifiant TMDB de la série
        /// - season_number (int) : numéro de saison
        ///
        /// Output :
        /// - season (TmdbSeason | null) : saison, null si inconnue
        /// </summary>
        public async Task<TmdbSeason?> get_season(int tmdb_id, int season_number, CancellationToken cancellation = default)
        {
            var cache_key = $"season|{tmdb_id}|{season_number}";
            if (_cache.TryGetValue(cache_key, out TmdbSeason? hit) && hit is not null) return hit;

            var miss_key = $"miss|season|{tmdb_id}|{season_number}";
            if (_cache.TryGetValue(miss_key, out _)) return null;

            var (season, not_found) = await fetch_result<TmdbSeason>($"/tv/{tmdb_id}/season/{season_number}", cancellation: cancellation);
            if (season is null)
            {
                if (not_found) put(miss_key, "", _miss_ttl);
                return null;
            }

            season = await with_english_episodes(tmdb_id, season_number, season, cancellation);
            put(cache_key, season, _season_ttl);
            return season;
        }

        /// <summary>
        /// Fiche d'une personne, filmographie comprise.
        ///
        /// `combined_credits` rapporte films et séries en un seul appel, acteur et
        /// équipe confondus — d'où l'absence de seconde requête.
        ///
        /// Mise en cache, symétriquement à `get_item` : réponse **et** absence.
        /// C'était la seule méthode qui partait vers TMDB à chaque appel, alors
        /// qu'elle est justement celle dont l'identifiant vient de l'extérieur —
        /// une amplification de 1 pour 1 jusqu'au 429.
        ///
        /// Parametres :
        /// - tmdb_id (int) : identifiant TMDB de la personne
        ///
        /// Output :
        /// - person (TmdbPerson | null) : null si TMDB ne la connaît pas
        /// </summary>
        public async Task<TmdbPerson?> get_person(int tmdb_id)
        {
            var cache_key = $"person|{tmdb_id}";
            if (_cache.TryGetValue(cache_key, out TmdbPerson? hit) && hit is not null) return hit;

            var miss_key = $"miss|person|{tmdb_id}";
            if (_cache.TryGetValue(miss_key, out _)) return null;

            var (person, not_found) = await fetch_result<TmdbPerson>($"/person/{tmdb_id}", "&append_to_response=combined_credits");
            if (person is null)
            {
                if (not_found) put(miss_key, "", _miss_ttl);
                return null;
            }

            put(cache_key, person, _person_ttl);

            return person;
        }

        /// <summary>
        /// Range une valeur au cache, en lui donnant une taille pour que `SizeLimit`
        /// puisse compter.
        ///
        /// Parametres :
        /// - key (string) : clé de cache
        /// - value (object) : valeur à retenir
        /// - ttl (TimeSpan?) : durée de vie, celle des recherches par défaut
        /// </summary>
        private static void put(string key, object value, TimeSpan? ttl = null) =>
            _cache.Set(key, value, new MemoryCacheEntryOptions
            {
                // Taille 1 par entrée : le plafond se lit alors en nombre d'entrées,
                // ce qui est la grandeur qu'on veut borner ici.
                Size = 1,
                AbsoluteExpirationRelativeToNow = ttl ?? _search_ttl,
            });

        /// <summary>
        /// Vrai si le texte contient des caractères hors alphabet latin.
        /// Sert à détecter les titres « français » qui sont en réalité le titre
        /// original japonais, chinois ou coréen.
        /// </summary>
        /// <remarks>
        /// Public parce que les listes de découverte s'en servent aussi : `get_item`
        /// peut se replier sur l'anglais, mais une liste de vingt items ne le peut
        /// pas — ce serait un aller-retour par ligne. Elle écarte donc l'item, comme
        /// le fait le front web.
        /// </remarks>
        public static bool is_non_latin(string text)
        {
            foreach (var c in text)
                if (c > 0x2FFF) return true;

            return false;
        }

        /// <summary>
        /// Teste une clé TMDB **saisie**, avant tout enregistrement (page de réglages).
        ///
        /// Parametres :
        /// - key (string) : la clé à tester
        ///
        /// Output :
        /// - check (ServiceCheck) : vrai si TMDB l'accepte, sinon la raison
        /// </summary>
        public async Task<ServiceCheck> check(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return new ServiceCheck(false, "Enter a key first.");

            try
            {
                using var response = await _client.GetAsync($"{BaseUrl}/configuration?api_key={Uri.EscapeDataString(key.Trim())}");
                return response.StatusCode switch
                {
                    HttpStatusCode.OK => new ServiceCheck(true, "TMDB accepted the key."),
                    HttpStatusCode.Unauthorized => new ServiceCheck(false, "TMDB rejected the key (use the v3 \"API Key\", not the read access token)."),
                    _ => new ServiceCheck(false, $"TMDB answered HTTP {(int)response.StatusCode}."),
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return new ServiceCheck(false, $"TMDB is unreachable from the server: {ex.Message}");
            }
        }

        private async Task<T?> fetch<T>(string path, string extra = "", string? lang = null)
            where T : class
            => (await fetch_result<T>(path, extra, lang)).Value;

        /// <summary>
        /// Appel TMDB, en distinguant « TMDB ne connaît pas » d'« appel raté ».
        ///
        /// Seul un 404 est une réponse : il peut se mettre en cache. Un timeout, un 429 ou
        /// une clé absente sont passagers ; les cacher donnait dix minutes de « média
        /// introuvable » sur des médias bien réels.
        ///
        /// Parametres :
        /// - path (string) : chemin de l'API, sans la base
        /// - extra (string) : paramètres de requête supplémentaires, `&amp;…`
        /// - lang (string?) : langue demandée, celle des métadonnées du serveur si null
        ///
        /// Output :
        /// - result ((T?, bool)) : la réponse (null si rien) ; vrai si TMDB a répondu 404
        /// </summary>
        private async Task<(T? Value, bool NotFound)> fetch_result<T>(string path, string extra = "", string? lang = null, CancellationToken cancellation = default)
            where T : class
        {
            var key = Plugin.Instance?.Configuration?.TmdbApiKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                _logger.LogWarning("[EnhancedFin] Clé API TMDB non configurée");
                return (null, false);
            }

            var url = $"{BaseUrl}{path}?api_key={key}&language={lang ?? MetadataLanguage}{extra}";
            try
            {
                using var response = await _client.GetAsync(url, cancellation);
                if (response.StatusCode == HttpStatusCode.NotFound) return (null, true);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("[EnhancedFin] TMDB {Path} → HTTP {Code}", path, (int)response.StatusCode);
                    return (null, false);
                }

                var body = await response.Content.ReadAsStringAsync(cancellation);
                return (JsonSerializer.Deserialize<T>(body), false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                _logger.LogError("[EnhancedFin] TMDB {Path} a échoué : {Message}", path, ex.Message);
                return (null, false);
            }
        }
    }
}
