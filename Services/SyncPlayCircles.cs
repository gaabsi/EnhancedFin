using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.EnhancedFin.Services
{
    /// <summary>
    /// Qui peut inviter qui dans SyncPlay. **Seule règle**, utilisée par la liste
    /// (`GET syncplay/invitable`) comme par l'envoi (`POST syncplay/invite`) : un client qui
    /// contournerait la liste se heurte au même refus.
    /// </summary>
    public static class SyncPlayCircles
    {
        /// <summary>
        /// Comptes que `me` peut inviter : membres d'au moins un cercle commun, hors lui-même,
        /// hors administrateurs (jamais proposés) et comptes désactivés. Dans aucun cercle :
        /// personne.
        ///
        /// Parametres :
        /// - users (IUserManager) : les comptes Jellyfin
        /// - me (Guid) : l'expéditeur
        ///
        /// Output :
        /// - (IReadOnlyList&lt;User&gt;) : les comptes invitables, par nom
        /// </summary>
        public static IReadOnlyList<User> invitable(IUserManager users, Guid me)
        {
            var circles = Plugin.Instance?.Configuration?.SyncPlayCircles ?? [];
            var reachable = circles
                .Select(c => c.Members ?? [])
                .Where(members => members.Contains(me))
                .SelectMany(members => members)
                .Where(id => id != me)
                .ToHashSet();

            return reachable
                .Select(users.GetUserById)
                .OfType<User>()
                .Where(u => !u.HasPermission(PermissionKind.IsAdministrator)
                            && !u.HasPermission(PermissionKind.IsDisabled))
                .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
