using ETDucky.Gateway.Models;

namespace ETDucky.Gateway.Services;

public interface IAmtRelayService
{
    Task<AmtCommandResult> ExecuteAsync(AmtCommandRequest request, CancellationToken cancellationToken = default);
}
