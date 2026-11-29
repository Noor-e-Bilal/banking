using System.Security.Claims;
using Banking.Application.Feature3_DeviceAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Banking.Api.Controllers;

[ApiController]
[Route("api/v1/auth")]
public sealed class AuthController(DeviceAuthService authService) : ControllerBase
{
    public sealed record RegisterDeviceDto(Guid UserId, string DeviceFingerprint, string PublicKeyPem);
    public sealed record ChallengeDto(Guid DeviceId);
    public sealed record LoginDto(Guid DeviceId, Guid ChallengeId, string SignatureBase64);
    public sealed record RefreshDto(string RefreshToken);
    public sealed record RekeyDeviceDto(Guid DeviceId, string NewPublicKeyPem, string SecondaryVerificationProof);

    [HttpPost("devices/register")]
    [AllowAnonymous]
    public async Task<IActionResult> RegisterDevice([FromBody] RegisterDeviceDto body, CancellationToken ct)
    {
        var deviceId = await authService.RegisterDeviceAsync(body.UserId, body.DeviceFingerprint, body.PublicKeyPem, ct);
        return Ok(new { deviceId });
    }

    [HttpPost("challenge")]
    [AllowAnonymous]
    public async Task<IActionResult> RequestChallenge([FromBody] ChallengeDto body, CancellationToken ct)
    {
        var challenge = await authService.IssueLoginChallengeAsync(body.DeviceId.ToString(), ct);
        return Ok(challenge);
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginDto body, CancellationToken ct)
    {
        var tokens = await authService.LoginWithDeviceSignatureAsync(
            body.DeviceId.ToString(),
            body.ChallengeId.ToString(),
            body.SignatureBase64,
            ct);
        return Ok(tokens);
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> Refresh([FromBody] RefreshDto body, CancellationToken ct)
    {
        var tokens = await authService.RotateRefreshTokenAsync(body.RefreshToken, Guid.Empty.ToString(), ct);
        return Ok(tokens);
    }

    [HttpPost("devices/rekey")]
    [AllowAnonymous]
    public async Task<IActionResult> RekeyDevice([FromBody] RekeyDeviceDto body, CancellationToken ct)
    {
        await authService.RekeyDeviceAsync(body.DeviceId.ToString(), body.NewPublicKeyPem, bool.Parse(body.SecondaryVerificationProof), ct);
        return Ok(new { status = "REKEYED" });
    }

    [HttpGet("me")]
    [Authorize]
    public IActionResult Me()
    {
        return Ok(new
        {
            userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"),
            deviceId = User.FindFirstValue("device_id"),
            keyVersion = User.FindFirstValue("key_version")
        });
    }
}
