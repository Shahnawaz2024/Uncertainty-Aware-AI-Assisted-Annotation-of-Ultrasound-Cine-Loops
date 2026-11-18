using System.Text;
using EchoWave.Api;
using EchoWave.Application.Services;
using EchoWave.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// JSON logs (LLD 11.3); each request's log lines share its RequestId scope.
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;
    options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    options.UseUtcTimestamp = true;
});

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddApplication();

var jwt = builder.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
jwt.Validate();
builder.Services.AddSingleton(jwt);
builder.Services.AddSingleton<TokenService>();
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
            NameClaimType = "name",
            RoleClaimType = "role",
            ClockSkew = TimeSpan.FromMinutes(1),
        };
        options.Events = new JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                context.HandleResponse();
                await Errors.WriteAsync(context.HttpContext, StatusCodes.Status401Unauthorized, "E01", "Sign in to continue.");
            },
            OnForbidden = context =>
                Errors.WriteAsync(context.HttpContext, StatusCodes.Status403Forbidden, "E02", "Your role cannot perform this action."),
        };
    });
builder.Services.AddAuthorization();

builder.Services
    .AddControllers()
    .AddJsonOptions(options => Errors.Configure(options.JsonSerializerOptions))
    .ConfigureApiBehaviorOptions(options => options.InvalidModelStateResponseFactory = Errors.InvalidModelState);
builder.Services.AddExceptionHandler<ErrorHandler>();
builder.Services.AddProblemDetails();
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = Limits.UploadBytes);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = Limits.UploadBytes);
builder.Services.AddOpenApi();

var app = builder.Build();

app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<IdempotencyMiddleware>(); // after sign-in, so keys belong to a user (LLD 11.2)
app.MapControllers();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    await DevelopmentSetup.RunAsync(app.Services, app.Configuration, app.Logger);
}

app.Run();

/// <summary>Lets the integration tests start the API with WebApplicationFactory.</summary>
public partial class Program;
