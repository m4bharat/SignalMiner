using Microsoft.AspNetCore.Mvc;
using SignalMiner.Api.Dtos;
using SignalMiner.Application;

namespace SignalMiner.Api.Controllers;

[ApiController]
[Route("api/email-verification")]
public sealed class EmailVerificationController(ILeadEmailVerificationService verification) : ControllerBase
{
    [HttpGet("targets")]
    public async Task<ActionResult> Targets(CancellationToken cancellationToken) =>
        Ok(await verification.GetTargetsAsync(cancellationToken));

    [HttpPost("leads/{id:guid}")]
    public async Task<ActionResult<LeadDto>> Verify(Guid id, VerifyLeadEmailRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ExpectedEmail))
            return BadRequest(new { message = "Supply the email address from the verification list." });
        try
        {
            var result = await verification.VerifyAsync(id, request.ExpectedEmail, cancellationToken);
            var lead = LeadDto.From(result.Lead);
            return result.ServiceUnavailable
                ? StatusCode(503, new { message = "Verification service unavailable. The result was saved as unavailable; no email was sent.", lead })
                : Ok(lead);
        }
        catch (ManualEmailException ex) { return StatusCode(ex.StatusCode, new { message = ex.Message }); }
    }
}
