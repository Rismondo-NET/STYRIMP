using System.Threading;
using System.Threading.Tasks;
using Platform.Core.Models;

namespace Platform.Core.Services
{
    public interface IIdentityAccessService
    {
        /// <summary>Finishes a sign-in: checks the organisation, and creates or updates the user record.</summary>
        Task<AuthenticatedUserContext> GetCurrentUserAsync(AuthenticatedUserInput input, CancellationToken cancellationToken = default);
        /// <summary>Reads what the signed-in user may do right now. Changes nothing.</summary>
        Task<ResolvedRequestContext> ResolveRequestContextAsync(AuthenticatedUserInput input, CancellationToken cancellationToken = default);
    }
}
