// Copyright (C) 2025-2026  Lukas Eßmann
// 
//      This program is free software: you can redistribute it and/or modify
//      it under the terms of the GNU Affero General Public License as published
//      by the Free Software Foundation, either version 3 of the License, or
//      (at your option) any later version.
// 
//      This program is distributed in the hope that it will be useful,
//      but WITHOUT ANY WARRANTY; without even the implied warranty of
//      MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//      GNU Affero General Public License for more details.
// 
//      You should have received a copy of the GNU Affero General Public License
//      along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Security.Claims;
using BinStash.Core.Auth;
using BinStash.Core.Entities;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Data;
using BinStash.Server.Configuration;
using BinStash.Server.HostedServices;
using BinStash.Server.Services.ChunkStores;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BinStash.Server.Endpoints;

public static class SetupEndpoints
{
    public static RouteGroupBuilder MapSetupEndpoints(this IEndpointRouteBuilder app)
    {
        /* Setup API and workflow:
         * 1. Claim setup code (anonymous) - issues setup cookie
         * 2. Authenticated setup steps:
         * 3. Set tenancy mode (Single/Multi)
         * 4. If Single: Configure single tenant
         * 5. If Multi: (skip)
         * 6. Ensure local chunk-store
         * 7. Create storage class(es)
         * 8. If Multi: Configure default storage class mappings
         * 9. If Single: Configure storage mappings for single tenant
         * 10. If Multi: Create instance admin user
         * 11. If Single: Create tenant admin user
         * 12. Review details (continue or start over)
         * 13. Finish setup
         */
        
        // TODO: If instance admin user: Show instance admin dashboard and stuff
        
        var group = app.MapGroup("/api/setup")
            .WithTags("Setup")
            .AddEndpointFilter(RefuseAfterSetupAsync);

        group.MapPost("/claim", ClaimAsync)
            .AllowAnonymous();
        group.MapGet("/status", StatusAsync)
            .WithDescription("Get current setup status.")
            .AllowAnonymous();
        
        group.MapPost("/tenancy", SetTenancyAsync)
            .WithDescription("Set tenancy mode for this instance.")
            .RequireAuthorization("SetupAuth");
        group.MapPost("/default-tenant", ConfigureDefaultTenantAsync)
            .WithDescription("Configure default tenant for single tenancy mode.")
            .RequireAuthorization("SetupAuth");
        group.MapGet("/chunk-stores/enabled-types", GetChunkStoreTypes)
            .WithDescription("Get available chunk store types.")
            .RequireAuthorization("SetupAuth");
        group.MapGet("/chunk-stores", ChunkStoreEndpoints.ListChunkStoresAsync).RequireAuthorization("SetupAuth");
        group.MapPost("/chunk-stores/create", ChunkStoreEndpoints.CreateChunkStoreAsync).RequireAuthorization("SetupAuth");
        group.MapPost("/chunk-stores", EnsureChunkStoreAsync).RequireAuthorization("SetupAuth");
        group.MapPost("/storage-class", EnsureStorageClassesAsync).RequireAuthorization("SetupAuth");
        group.MapPost("/storage/defaults", EnsureStorageDefaultsAsync).RequireAuthorization("SetupAuth");
        group.MapPost("/admin", CreateAdminAsync).RequireAuthorization("SetupAuth");
        group.MapPost("/finish", FinishAsync).RequireAuthorization("SetupAuth");
        group.MapPost("/logout", LogoutSetupAsync)
            .WithDescription("Logout from setup session.")
            .RequireAuthorization("SetupAuth");

        return group;
    }

    private static async Task<IResult> ClaimAsync(ClaimRequest req, HttpContext http, BinStashDbContext db, IPasswordHasher<SetupCode> hasher)
    {
        var state = await db.SetupStates.SingleOrDefaultAsync(x => x.Id == 1);
        if (state is null || state.IsInitialized)
            return Results.Conflict("already_initialized");

        var code = await db.SetupCodes.SingleOrDefaultAsync(x => x.Id == 1);
        if (code is null)
            return Results.Problem("Setup code not available. Check server logs.", statusCode: 500);

        var now = DateTimeOffset.UtcNow;

        if (code.LockedUntil is not null && code.LockedUntil > now)
            return Results.Problem("Too many attempts. Try again later.", statusCode: 429);

        if (code.ExpiresAt <= now)
            return Results.Problem("Setup code expired. Restart service to generate a new one.", statusCode: 400);

        var vr = hasher.VerifyHashedPassword(code, code.CodeHash, req.Code);
        if (vr == PasswordVerificationResult.Failed)
        {
            code.AttemptCount++;
            if (code.AttemptCount >= 10)
                code.LockedUntil = now.AddMinutes(10);

            await db.SaveChangesAsync();
            return Results.Unauthorized();
        }
        
        // consume code
        code.ConsumedAt = now;
        state.ClaimedAt = now;
        await db.SaveChangesAsync();

        // sign in setup cookie
        var identity = new ClaimsIdentity("Setup");
        identity.AddClaim(new Claim("setup", "true"));
        identity.AddClaim(new Claim("setupVersion", state.SetupVersion.ToString()));

        await http.SignInAsync("Setup", new ClaimsPrincipal(identity));

        return Results.Ok(new { ok = true });
    }

    /// <summary>
    /// Closes every setup route once setup has finished, except the anonymous status and logout.
    /// </summary>
    /// <remarks>
    /// The setup cookie stays valid for up to 15 minutes after <c>finish</c>, and several steps
    /// had no check of their own: <c>default-tenant</c> would create a tenant and repoint the
    /// default tenant, <c>chunk-stores/create</c> would add a chunk store, and <c>status</c> listed
    /// the instance's administrators — to whoever held the setup code, on a running instance.
    /// One check here covers every route, including ones added later.
    /// </remarks>
    private static async ValueTask<object?> RefuseAfterSetupAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var path = ctx.HttpContext.Request.Path;
        if (path.StartsWithSegments("/api/setup/status", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/setup/logout", StringComparison.OrdinalIgnoreCase))
            return await next(ctx);

        var db = ctx.HttpContext.RequestServices.GetRequiredService<BinStashDbContext>();
        var initialized = await db.SetupStates.AsNoTracking().AnyAsync(x => x.Id == 1 && x.IsInitialized);
        return initialized
            ? SetupProblem(StatusCodes.Status409Conflict, "Setup is already complete.")
            : await next(ctx);
    }

    private static async Task<IResult> StatusAsync(HttpContext http, BinStashDbContext db)
    {
        var state = await db.SetupStates.AsNoTracking().SingleAsync(x => x.Id == 1);
        
        // Check if signed in and the setup claim is present and true
        var authResult = await http.AuthenticateAsync("Setup");
        var isSetupAuthenticated = authResult.Succeeded
                        && authResult.Principal?.FindFirstValue("setup") == "true";
        
        // Once setup has finished, the setup session sees no more than anyone else.
        if (!isSetupAuthenticated || state.IsInitialized)
        {
            // Not authenticated for setup, only return limited status
            if (state.IsInitialized)
                return Results.Ok(new
                {
                    state.IsInitialized
                });
            return Results.Ok(new
            {
                state.IsInitialized,
                CurrentStep = "Claim"
            });
        }
        
        return Results.Ok(new
        {
            state.IsInitialized,
            state.CurrentStep,
            state.SetupVersion,
            Data = new
            {
                state.TenancyMode,
                ChunkStores = db.ChunkStores.Select(x => new { x.Id, x.Name, x.Type, x.BackendSettings }).ToList(),
                StorageClasses = db.StorageClasses.Select(x => new { x.Name, x.DisplayName, x.Description }).ToList(),
                StorageClassDefaultMappings = db.StorageClassDefaultMappings.Select(x => new { x.StorageClassName, x.ChunkStoreId, x.IsDefault, x.IsEnabled }).ToList(),
                Tenants = db.Tenants.Select(x => new { x.Id, x.Name, x.Slug }).ToList(),
                InstanceAdmins = db.Users.Where(u => db.UserRoles.Any(ur => ur.UserId == u.Id && ur.RoleId == db.Roles.Where(r => r.Name == "InstanceAdmin").Select(r => r.Id).FirstOrDefault()))
                    .Select(u => new { u.Id, u.Email, u.FirstName, u.LastName }).ToList(),
                TenantAdmins = db.Users.Where(u => db.TenantRoleAssignments.Any(tr => tr.UserId == u.Id && tr.RoleName == "TenantAdmin"))
                    .Select(u => new { u.Id, u.Email, u.FirstName, u.LastName }).ToList()
            }
        });
    }

    // The setup endpoints use IOptionsSnapshot (re-bound per request) rather than
    // IOptions (a process-wide singleton cached on first .Value access). DefaultTenantId
    // is created mid-flow (ConfigureDefaultTenantAsync); a singleton resolved earlier —
    // e.g. when Tenancy:Mode is supplied via appsettings/env and read here — would freeze
    // it at Guid.Empty and break the later storage-defaults step.
    private static async Task<IResult> SetTenancyAsync(SetTenancyRequest req, BinStashDbContext db, IConfiguration config, IOptionsSnapshot<TenancySettings> tenancyOpts)
    {
        var state = await db.SetupStates.SingleAsync(x => x.Id == 1);
        if (state.IsInitialized) return Results.Conflict("already_initialized");

        // effective mode (appsettings/env overrides DB due to provider ordering)
        // but during setup we write to DB when not set in appsettings.
        var locked = !string.IsNullOrWhiteSpace(config["Tenancy:Mode"]);

        var mode = locked
            ? tenancyOpts.Value.Mode.ToString()
            : req.Mode;

        if (mode is not ("Single" or "Multi"))
            return Results.BadRequest("Mode must be 'Single' or 'Multi'.");

        if (!locked)
            await UpsertSetting(db, "Tenancy:Mode", mode);

        // Delete default tenant if it exists, since it's only relevant for single tenancy mode
        var defaultTenantId = Guid.Parse("070a5385-0000-0000-0000-a9e298bb5a02");
        var defaultTenant = await db.Tenants.SingleOrDefaultAsync(x => x.Id == defaultTenantId);
        if (defaultTenant is not null)
        {
            db.Tenants.Remove(defaultTenant);
        }
        
        state.TenancyMode = mode;
        state.CurrentStep = mode switch
        {
            "Single" => "DefaultTenant",
            "Multi" => "ChunkStore",
            _ => state.CurrentStep
        };
        await db.SaveChangesAsync();

        ReloadConfig(config);

        return Results.Ok(new { mode, locked });
    }
    
    private static async Task<IResult> ConfigureDefaultTenantAsync(ConfigureDefaultTenantRequest req, BinStashDbContext db, IConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Slug))
            return Results.BadRequest("Name and Slug are required.");
        
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Name = req.Name,
            Slug = req.Slug,
            // CreatedByUserId is intentionally left null: this default tenant is created
            // during setup, before any user account exists. User-created tenants
            // (TenantMutationService.CreateTenantAsync) always stamp the creating user.
        };
        db.Tenants.Add(tenant);
        
        config["Tenancy:DefaultTenantId"] = tenant.Id.ToString();
        
        var state = await db.SetupStates.SingleAsync(x => x.Id == 1);
        state.CurrentStep = "ChunkStore";
        await db.SaveChangesAsync();
        
        ReloadConfig(config);
        
        return Results.Ok(new { tenantId = tenant.Id });
    }

    private static IResult GetChunkStoreTypes()
    {
        var types = Enum.GetValues<ChunkStoreType>()
            .Select(x => new { name = x.ToString(), value = (int)x })
            .ToList();
        return Results.Ok(types);
    }
    
    private static async Task<IResult> EnsureChunkStoreAsync(EnsureChunkStoreRequest req, BinStashDbContext db, IChunkStoreService chunkStoreService, IChunkStoreStorageFactory storageFactory)
    {
        var state = await db.SetupStates.SingleAsync(x => x.Id == 1);
        if (state.IsInitialized) 
            return Results.Conflict("already_initialized");
        
        if (req.Skip)
        {
            if (!await db.ChunkStores.AnyAsync())
                return Results.BadRequest("No chunk store exists to skip to next step.");
            state.CurrentStep = "StorageClass";
            await db.SaveChangesAsync();
            return Results.Ok(new { });
        }

        if (string.IsNullOrWhiteSpace(req.Name))
            return Results.BadRequest("Name required.");
        if (string.IsNullOrWhiteSpace(req.LocalPath))
            return Results.BadRequest("LocalPath required.");

        if (!Directory.Exists(req.LocalPath))
            Directory.CreateDirectory(req.LocalPath);

        // idempotent by name
        var existing = await db.ChunkStores.SingleOrDefaultAsync(x => x.Name == req.Name);
        if (existing is null)
        {
            var backendSettings = req.Type switch
            {
                ChunkStoreType.Local => (ChunkStoreBackendSettings)new LocalFolderBackendSettings { Path = req.LocalPath! },
                _ => throw new ArgumentOutOfRangeException(nameof(req.Type), req.Type, "Unsupported chunk store type.")
            };
            var store = new ChunkStore(req.Name, req.Type, backendSettings);
            if (!ChunkStoreLockBootstrapper.TryOpenNewStore(storageFactory, store, out var lockError))
                return Results.Conflict(lockError);

            db.ChunkStores.Add(store);
            await db.SaveChangesAsync();
            existing = store;
        }

        state.CurrentStep = "StorageClass";
        await db.SaveChangesAsync();

        return Results.Ok(new { chunkStoreId = existing.Id });
    }
    
    private static async Task<IResult> EnsureStorageClassesAsync(EnsureStorageClassesRequest req, BinStashDbContext db)
    {
        var state = await db.SetupStates.SingleAsync(x => x.Id == 1);
        if (state.IsInitialized)
            return Results.Conflict("already_initialized");

        if (req.StorageClasses.Count == 0)
            return Results.BadRequest("At least one storage class is required.");

        foreach (var scReq in req.StorageClasses)
        {
            if (string.IsNullOrWhiteSpace(scReq.Name))
                return Results.BadRequest("Name required for each storage class.");

            // idempotent by name
            var existing = await db.StorageClasses.SingleOrDefaultAsync(x => x.Name == scReq.Name);
            if (existing is null)
            {
                var sc = new StorageClass
                {
                    Name = scReq.Name.ToLowerInvariant(),
                    DisplayName = scReq.DisplayName,
                    Description = string.IsNullOrEmpty(scReq.Description) ? "Created during setup" : scReq.Description
                };
                db.StorageClasses.Add(sc);
                await db.SaveChangesAsync();
            }
        }
        
        state.CurrentStep = "StorageClassDefaultMappings";
        await db.SaveChangesAsync();
        return Results.Ok(new { });
    }
    
    private static async Task<IResult> EnsureStorageDefaultsAsync(EnsureStorageDefaultsRequest req, BinStashDbContext db, IOptionsSnapshot<TenancySettings> tenancyOpts)
    {
        if (req.StorageClassDefaultMappings.Count == 0) 
            return Results.BadRequest("At least one storage class default mapping is required.");
        var state = await db.SetupStates.SingleAsync(x => x.Id == 1);
        if (state.IsInitialized) return Results.Conflict("already_initialized");

        var mode = state.TenancyMode ?? tenancyOpts.Value.Mode.ToString();
        //if (store is null) return Results.BadRequest("No ChunkStore exists.");
        //if ()

        foreach (var mapping in req.StorageClassDefaultMappings)
        {
            db.StorageClassDefaultMappings.Add(new StorageClassDefaultMapping
            {
                StorageClassName = mapping.StorageClassName,
                ChunkStoreId = mapping.ChunkStoreId,
                IsDefault = mapping.IsDefault,
                IsEnabled = mapping.IsEnabled,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
        await db.SaveChangesAsync();

        if (mode == "Single")
        {
            var tenantId = tenancyOpts.Value.DefaultTenantId;
            if (tenantId == Guid.Empty)
                return Results.BadRequest("Single tenant not configured yet (TenantId missing).");

            var anyMapping = await db.StorageClassMappings.AnyAsync(x => x.TenantId == tenantId);
            if (!anyMapping)
            {
                foreach (var storageClassDefaultMapping in db.StorageClassDefaultMappings)
                {
                    db.StorageClassMappings.Add(new StorageClassMapping
                    {
                        TenantId = tenantId,
                        StorageClassName = storageClassDefaultMapping.StorageClassName,
                        ChunkStoreId = storageClassDefaultMapping.ChunkStoreId,
                        IsDefault = storageClassDefaultMapping.IsDefault,
                        IsEnabled = storageClassDefaultMapping.IsEnabled,
                        CreatedAt = DateTimeOffset.UtcNow
                    });
                }
                await db.SaveChangesAsync();
            }
        }

        state.CurrentStep = "InstanceAdmin";
        await db.SaveChangesAsync();
        return Results.Ok(new {});
    }

    /// <summary>
    /// Creates the setup administrator.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The whole request is validated before anything is written: an earlier version created the
    /// account first and only then refused a workspace-admin flag that multi-tenant mode has no
    /// workspace for, leaving an account without any role behind — and <c>finish</c> then
    /// completed setup with no instance administrator at all.
    /// </para>
    /// <para>
    /// What is written (the account, its roles, the next step) is written in one transaction, so a
    /// failure part-way leaves nothing behind. A retry is still safe when an earlier attempt did
    /// leave an account (an instance set up before this fix): an account without any role or
    /// membership is adopted when the supplied password is its password, checked with lockout
    /// counting; any other existing account is refused.
    /// </para>
    /// </remarks>
    private static async Task<IResult> CreateAdminAsync(
        CreateAdminRequest req,
        BinStashDbContext db,
        UserManager<BinStashUser> users,
        RoleManager<IdentityRole<Guid>> roles,
        IOptionsSnapshot<TenancySettings> tenancyOpts
    )
    {
        var state = await db.SetupStates.SingleAsync(x => x.Id == 1);
        if (state.IsInitialized)
            return SetupProblem(StatusCodes.Status409Conflict, "Setup is already complete.");

        var mode = state.TenancyMode ?? tenancyOpts.Value.Mode.ToString();
        if (mode is not ("Single" or "Multi"))
            return SetupProblem(StatusCodes.Status400BadRequest, "Choose the tenancy mode before creating the administrator.");

        // ---- validate everything before writing anything --------------------------------------

        if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password))
            return SetupProblem(StatusCodes.Status400BadRequest, "Email and password are required.");

        if (mode == "Multi")
        {
            if (req.IsTenantAdmin)
                return SetupProblem(StatusCodes.Status400BadRequest,
                    "In multi-tenant mode there is no default workspace to administer, so the administrator " +
                    "cannot be a workspace administrator (isTenantAdmin must be false). Workspace administrators " +
                    "are assigned when workspaces are created.");
            if (!req.IsInstanceAdmin)
                return SetupProblem(StatusCodes.Status400BadRequest,
                    "In multi-tenant mode the setup administrator must be an instance administrator (isInstanceAdmin must be true).");
        }
        else if (!req.IsInstanceAdmin && !req.IsTenantAdmin)
        {
            return SetupProblem(StatusCodes.Status400BadRequest,
                "The administrator must be an instance administrator, a workspace administrator, or both.");
        }

        var tenantId = Guid.Empty;
        if (req.IsTenantAdmin)
        {
            tenantId = tenancyOpts.Value.DefaultTenantId;
            if (tenantId == Guid.Empty || !await db.Tenants.AnyAsync(x => x.Id == tenantId))
                return SetupProblem(StatusCodes.Status400BadRequest, "The default workspace is not configured yet; complete the workspace step first.");
        }

        var user = await users.FindByEmailAsync(req.Email);
        var isNew = user is null;
        if (user is not null)
        {
            // Adopted only when it can be nothing but the wizard's own half-created account from an
            // earlier attempt — no role, no membership, lockout on — and the caller knows its
            // password. Every refusal reads the same, so it tells nothing about the password.
            if (!await IsAdoptableLeftoverAsync(db, users, user))
                return AccountExistsProblem();

            // Counted like a sign-in, so the setup code is no way round the lockout.
            if (await users.IsLockedOutAsync(user))
                return SetupProblem(StatusCodes.Status423Locked, "This account is locked after too many failed attempts. Try again later or use another email.");

            if (!await users.CheckPasswordAsync(user, req.Password))
            {
                await users.AccessFailedAsync(user);
                return AccountExistsProblem();
            }

            await users.ResetAccessFailedCountAsync(user);
        }
        else
        {
            user = new BinStashUser
            {
                Id = Guid.CreateVersion7(),
                Email = req.Email,
                UserName = req.Email,
                EmailConfirmed = true,
                FirstName = req.FirstName ?? "Admin",
                LastName = req.LastName ?? "User",
                OnboardingCompleted = true
            };

            var problems = new List<string>();
            foreach (var validator in users.UserValidators)
            {
                var result = await validator.ValidateAsync(users, user);
                problems.AddRange(result.Errors.Select(e => e.Description));
            }
            foreach (var validator in users.PasswordValidators)
            {
                var result = await validator.ValidateAsync(users, user, req.Password);
                problems.AddRange(result.Errors.Select(e => e.Description));
            }
            if (problems.Count > 0)
                return SetupProblem(StatusCodes.Status400BadRequest, string.Join(" ", problems));
        }

        // ---- write, all or nothing ---------------------------------------------------------------

        await using var tx = await db.Database.BeginTransactionAsync();

        if (isNew)
        {
            var cr = await users.CreateAsync(user, req.Password);
            if (!cr.Succeeded)
                return SetupProblem(StatusCodes.Status400BadRequest, string.Join(" ", cr.Errors.Select(e => e.Description)));
        }

        if (req.IsTenantAdmin)
        {
            // membership
            if (!await db.TenantMembers.AnyAsync(x => x.TenantId == tenantId && x.UserId == user.Id))
            {
                db.TenantMembers.Add(new TenantMember
                {
                    TenantId = tenantId,
                    UserId = user.Id,
                    JoinedAt = DateTimeOffset.UtcNow
                });
            }

            // role assignment
            if (!await db.TenantRoleAssignments.AnyAsync(x => x.TenantId == tenantId && x.UserId == user.Id && x.RoleName == "TenantAdmin"))
            {
                db.TenantRoleAssignments.Add(new TenantRoleAssignment
                {
                    TenantId = tenantId,
                    UserId = user.Id,
                    RoleName = "TenantAdmin",
                    GrantedAt = DateTimeOffset.UtcNow
                });
            }

            await db.SaveChangesAsync();
        }

        if (req.IsInstanceAdmin)
        {
            const string roleName = "InstanceAdmin";
            if (!await roles.RoleExistsAsync(roleName))
            {
                var rr = await roles.CreateAsync(new IdentityRole<Guid>(roleName));
                if (!rr.Succeeded)
                    return SetupProblem(StatusCodes.Status400BadRequest, string.Join(" ", rr.Errors.Select(e => e.Description)));
            }

            if (!await users.IsInRoleAsync(user, roleName))
            {
                var ar = await users.AddToRoleAsync(user, roleName);
                if (!ar.Succeeded)
                    return SetupProblem(StatusCodes.Status400BadRequest, string.Join(" ", ar.Errors.Select(e => e.Description)));
            }
        }

        // Single mode needs a workspace administrator too; ask for one only if there is none yet.
        var needsTenantAdmin = mode == "Single"
                               && !await db.TenantRoleAssignments.AnyAsync(x => x.TenantId == tenancyOpts.Value.DefaultTenantId && x.RoleName == "TenantAdmin");
        state.CurrentStep = needsTenantAdmin ? "TenantAdmin" : "Review";
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        return Results.Ok(new {});
    }

    private static async Task<IResult> FinishAsync(
        BinStashDbContext db,
        IConfiguration config,
        IOptionsSnapshot<TenancySettings> tenancyOpts
    )
    {
        var state = await db.SetupStates.SingleAsync(x => x.Id == 1);
        if (state.IsInitialized)
            return SetupProblem(StatusCodes.Status409Conflict, "Setup is already complete.");

        var mode = state.TenancyMode ?? tenancyOpts.Value.Mode.ToString();
        if (mode is not ("Single" or "Multi"))
            return SetupProblem(StatusCodes.Status400BadRequest, "Tenancy mode not set.");

        // invariants
        if (!await db.ChunkStores.AnyAsync())
            return SetupProblem(StatusCodes.Status400BadRequest, "At least one chunk store is required.");

        if (!await db.StorageClasses.AnyAsync())
            return SetupProblem(StatusCodes.Status400BadRequest, "At least one storage class is required.");

        if (mode == "Single")
        {
            var tenantId = tenancyOpts.Value.DefaultTenantId;
            if (tenantId == Guid.Empty) return SetupProblem(StatusCodes.Status400BadRequest, "Single tenant TenantId missing.");
            if (!await db.Tenants.AnyAsync(x => x.Id == tenantId)) return SetupProblem(StatusCodes.Status400BadRequest, "Tenant missing.");
            if (!await db.StorageClassMappings.AnyAsync(x => x.TenantId == tenantId && x.IsDefault))
                return SetupProblem(StatusCodes.Status400BadRequest, "Default storage mapping missing for tenant.");
        }
        else
        {
            if (!await db.StorageClassDefaultMappings.AnyAsync(x => x.IsDefault))
                return SetupProblem(StatusCodes.Status400BadRequest, "Default storage mapping template missing.");
        }

        // Without an instance administrator nobody can manage the instance once setup is closed,
        // and setup cannot be reopened. A missing administrator sends the wizard back to that step.
        var instanceAdminExists = await db.UserRoles.AnyAsync(ur =>
            db.Roles.Any(r => r.Id == ur.RoleId && r.Name == "InstanceAdmin")
            && db.Users.Any(u => u.Id == ur.UserId));
        var tenantAdminMissing = mode == "Single"
                                 && !await db.TenantRoleAssignments.AnyAsync(x => x.TenantId == tenancyOpts.Value.DefaultTenantId && x.RoleName == "TenantAdmin");
        if (!instanceAdminExists || tenantAdminMissing)
        {
            state.CurrentStep = "InstanceAdmin";
            await db.SaveChangesAsync();
            return SetupProblem(StatusCodes.Status400BadRequest, !instanceAdminExists
                ? "No instance administrator exists. Create the administrator account before finishing setup."
                : "No workspace administrator exists. Create the administrator account before finishing setup.");
        }

        // Defaults for a fresh instance — only where nothing is configured yet.
        SetDefaultIfUnset(config, "Email:Provider", "None");
        SetDefaultIfUnset(config, "Instance:Mode", "SelfHosted");

        state.IsInitialized = true;
        state.CompletedAt = DateTimeOffset.UtcNow;
        state.SetupVersion += 1;
        state.CurrentStep = "Done";
        await db.SaveChangesAsync();

        ReloadConfig(config);

        return Results.Ok(new { ok = true });
    }

    /// <summary>
    /// A setup refusal as problem+json with the reason in <c>detail</c>, which is what the wizard
    /// shows; a bare <c>BadRequest("…")</c> reached it only as "Bad Request".
    /// </summary>
    private static IResult SetupProblem(int status, string detail)
        => Results.Problem(detail: detail, statusCode: status);

    private static IResult AccountExistsProblem()
        => SetupProblem(StatusCodes.Status409Conflict, "An account with this email already exists and cannot be used for setup. Use another email.");

    /// <summary>
    /// Whether <paramref name="user"/> carries nothing an account in use would: no instance role,
    /// no tenant membership or role, no repository grant. Only such an account — what an earlier,
    /// failed admin step left behind — may be taken over by the setup administrator. An account
    /// without lockout is never taken over: its password could be guessed without limit.
    /// </summary>
    private static async Task<bool> IsAdoptableLeftoverAsync(BinStashDbContext db, UserManager<BinStashUser> users, BinStashUser user)
    {
        if (!user.LockoutEnabled)
            return false;
        if ((await users.GetRolesAsync(user)).Count > 0)
            return false;
        if (await db.TenantMembers.AnyAsync(x => x.UserId == user.Id))
            return false;
        if (await db.TenantRoleAssignments.AnyAsync(x => x.UserId == user.Id))
            return false;
        return !await db.RepositoryRoleAssignments.AnyAsync(x => x.SubjectType == SubjectType.User && x.SubjectId == user.Id);
    }
    private static async Task<IResult> LogoutSetupAsync(HttpContext http, IConfiguration _)
    {
        await http.SignOutAsync("Setup");
        return Results.Ok(new { ok = true });
    }

    private static async Task UpsertSetting(BinStashDbContext db, string key, string value)
    {
        var existing = await db.InstanceSettings.SingleOrDefaultAsync(x => x.Key == key);
        if (existing is null)
        {
            db.InstanceSettings.Add(new InstanceSetting
            {
                Key = key,
                Value = value,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            existing.Value = value;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Writes <paramref name="value"/> only when <paramref name="key"/> has no value in any
    /// configuration source.
    /// </summary>
    /// <remarks>
    /// The indexer on the configuration root writes to every provider, including environment
    /// variables and appsettings. Writing a default unconditionally would therefore replace an
    /// operator's <c>Email__Provider=Smtp</c> in memory with <c>None</c>, so no mail went out until
    /// the next restart.
    /// </remarks>
    internal static void SetDefaultIfUnset(IConfiguration cfg, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(cfg[key]))
            cfg[key] = value;
    }

    private static void ReloadConfig(IConfiguration cfg)
    {
        if (cfg is IConfigurationRoot root)
            root.Reload();
    }

    // DTOs
    public sealed record ClaimRequest(string Code);
    public sealed record SetTenancyRequest(string Mode);
    public sealed record ConfigureDefaultTenantRequest(string Name, string Slug);
    public sealed record EnsureChunkStoreRequest(ChunkStoreType Type, string Name, string LocalPath, bool Skip = false);
    public sealed record EnsureStorageClassRequest(string Name, string DisplayName, string? Description);
    public sealed record EnsureStorageClassesRequest(List<EnsureStorageClassRequest> StorageClasses);
    public sealed record EnsureStorageDefaultsRequest(List<StorageClassDefaultMappingReq> StorageClassDefaultMappings);
    public sealed record StorageClassDefaultMappingReq(Guid ChunkStoreId, string StorageClassName, bool IsDefault, bool IsEnabled);
    public sealed record CreateAdminRequest(bool IsTenantAdmin, bool IsInstanceAdmin, string Email, string Password, string? FirstName, string? LastName);
}