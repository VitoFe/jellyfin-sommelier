using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Net.Mime;
using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MlRecommendations.Engine;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.MlRecommendations.Api;

/// <summary>
/// Endpoints the core API does not offer: personalised picks without a source item, explanations and model status.
/// </summary>
[ApiController]
[Authorize]
[Route("MlRecommendations")]
[Produces(MediaTypeNames.Application.Json)]
public class MlRecommendationsController : ControllerBase
{
    // Same values as Jellyfin.Api's InternalClaimTypes.UserId and UserRoles.Administrator, which plugins cannot reference.
    private const string UserIdClaimType = "Jellyfin-UserId";
    private const string AdministratorRole = "Administrator";

    private readonly RecommendationService _service;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;

    /// <summary>
    /// Initializes a new instance of the <see cref="MlRecommendationsController"/> class.
    /// </summary>
    /// <param name="service">The recommendation service.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="dtoService">The DTO service.</param>
    public MlRecommendationsController(RecommendationService service, IUserManager userManager, IDtoService dtoService)
    {
        _service = service;
        _userManager = userManager;
        _dtoService = dtoService;
    }

    /// <summary>
    /// Gets personalised picks for a user.
    /// </summary>
    /// <param name="userId">The user. Defaults to the caller; only administrators may ask for someone else.</param>
    /// <param name="type">Movie or Series.</param>
    /// <param name="limit">The maximum number of items.</param>
    /// <response code="200">The picks, best first. Empty until the first training has finished.</response>
    /// <response code="400">The type is not Movie or Series.</response>
    /// <response code="403">The caller asked for another user's picks without being an administrator.</response>
    /// <response code="404">The user does not exist.</response>
    /// <returns>The picks.</returns>
    [HttpGet("ForYou")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<QueryResult<BaseItemDto>> GetForYou(
        [FromQuery] Guid? userId,
        [FromQuery] BaseItemKind type = BaseItemKind.Movie,
        [FromQuery, Range(1, 200)] int limit = 20)
    {
        if (type is not (BaseItemKind.Movie or BaseItemKind.Series))
        {
            return BadRequest("Only Movie and Series are supported.");
        }

        if (!TryResolveUser(userId, out var user, out var error))
        {
            return error;
        }

        var dtoOptions = new DtoOptions();
        var items = _service.GetForYou(user, type, limit, dtoOptions);
        var dtos = _dtoService.GetBaseItemDtos(items, dtoOptions, user);
        return new QueryResult<BaseItemDto>(0, dtos.Count, dtos);
    }

    /// <summary>
    /// Explains why one item is considered similar to another.
    /// </summary>
    /// <param name="itemId">The source item.</param>
    /// <param name="candidateId">The recommended item.</param>
    /// <param name="top">How many shared features to return.</param>
    /// <response code="200">The shared features that weigh most, with their share of the cosine similarity.</response>
    /// <response code="404">One of the items is not in the model.</response>
    /// <returns>The contributions.</returns>
    [HttpGet("Explain")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<IReadOnlyList<FeatureContribution>> Explain(
        [FromQuery, Required] Guid itemId,
        [FromQuery, Required] Guid candidateId,
        [FromQuery, Range(1, 50)] int top = 10)
    {
        var contributions = _service.Explain(itemId, candidateId, top);
        return contributions is null ? NotFound() : Ok(contributions);
    }

    /// <summary>
    /// Gets the model status. Administrators only.
    /// </summary>
    /// <response code="200">Whether a model is loaded, its size and the last training time.</response>
    /// <returns>The model status.</returns>
    [HttpGet("Status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<ModelStatus> GetStatus() => _service.GetStatus();

    private bool TryResolveUser(Guid? requestedUserId, [NotNullWhen(true)] out User? user, [NotNullWhen(false)] out ActionResult? error)
    {
        user = null;
        error = null;

        var claim = User.FindFirstValue(UserIdClaimType);
        if (!Guid.TryParse(claim, out var callerId))
        {
            error = Forbid();
            return false;
        }

        var targetId = requestedUserId is { } requested && !requested.Equals(Guid.Empty) ? requested : callerId;
        if (!targetId.Equals(callerId) && !User.IsInRole(AdministratorRole))
        {
            error = Forbid();
            return false;
        }

        user = _userManager.GetUserById(targetId);
        if (user is null)
        {
            error = NotFound();
            return false;
        }

        return true;
    }
}
