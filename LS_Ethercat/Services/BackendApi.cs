using LS_Ethercat.Services;

namespace LS_Ethercat.Services;

public static class BackendApi
{
    private static readonly bool SingleAxisMode =
        !string.Equals(Environment.GetEnvironmentVariable("SINGLE_AXIS_MODE"), "false", StringComparison.OrdinalIgnoreCase);

    public static void MapBackendApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", () => Results.Ok(new { ok = true, timestamp = DateTime.UtcNow }));

        api.MapGet("/adapters", (EtherCATService service) =>
        {
            var adapters = service.GetNetworkAdapters()
                .Select(a => new { a.Index, a.Name, a.Description })
                .ToList();
            return Results.Ok(adapters);
        });

        api.MapPost("/connect", async (ConnectRequest req, EtherCATService service) =>
        {
            if (string.IsNullOrWhiteSpace(req.AdapterName))
            {
                return Results.BadRequest(new { ok = false, message = "adapterName is required" });
            }

            bool connected = await service.ConnectAsync(req.AdapterName);
            if (!connected)
            {
                return Results.BadRequest(new
                {
                    ok = false,
                    message = "Connect failed",
                    logs = service.Logs.TakeLast(20).ToList()
                });
            }

            return Results.Ok(new { ok = true, activeAxisCount = service.ActiveAxisCount });
        });

        api.MapPost("/disconnect", (EtherCATService service) =>
        {
            service.Disconnect();
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/logs", (EtherCATService service) =>
        {
            return Results.Ok(service.Logs);
        });

        api.MapGet("/status", (EtherCATService service) =>
        {
            var axes = Enumerable.Range(0, EtherCATService.AxisCount)
                .Select(axis =>
                {
                    var st = service.AxesStatus[axis];
                    return new AxisStatusDto(
                        axis,
                        axis < service.ActiveAxisCount,
                        st.Statusword,
                        st.CurrentPosition,
                        st.TargetPosition,
                        st.IsOperationEnabled,
                        st.IsFault,
                        st.ErrorCode,
                        st.State.ToString(),
                        st.LastUpdate,
                        service.ActualVelocities[axis],
                        service.ActualTorques[axis],
                        service.DigitalInputs[axis],
                        service.DigitalOutputs[axis]);
                })
                .ToList();

            return Results.Ok(new
            {
                isConnected = service.IsConnected,
                activeAxisCount = service.ActiveAxisCount,
                speedOverride = service.SpeedOverride,
                axes
            });
        });

        api.MapPost("/axis/{axis:int}/servo-on", async (int axis, EtherCATService service) =>
        {
            var error = ValidateAxis(service, axis);
            if (error is not null) return error;

            await service.ServoOnAsync(axis);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/axis/{axis:int}/servo-off", async (int axis, EtherCATService service) =>
        {
            var error = ValidateAxis(service, axis);
            if (error is not null) return error;

            await service.ServoOffAsync(axis);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/axis/{axis:int}/fault-reset", async (int axis, EtherCATService service) =>
        {
            var error = ValidateAxis(service, axis);
            if (error is not null) return error;

            await service.FaultResetAsync(axis);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/axis/{axis:int}/homing", async (int axis, EtherCATService service) =>
        {
            var error = ValidateAxis(service, axis);
            if (error is not null) return error;

            bool ok = await service.PerformHomingAsync(axis);
            return ok ? Results.Ok(new { ok = true }) : Results.BadRequest(new { ok = false, message = "Homing failed" });
        });

        api.MapPost("/axis/{axis:int}/move", async (int axis, MoveRequest req, EtherCATService service) =>
        {
            var error = ValidateAxis(service, axis);
            if (error is not null) return error;

            int target = req.Relative ? service.AxesStatus[axis].CurrentPosition + req.TargetPosition : req.TargetPosition;
            await service.MoveToPositionAsync(axis, target, req.Velocity);
            return Results.Ok(new { ok = true, targetPosition = target });
        });

        api.MapPost("/axis/{axis:int}/stop", (int axis, EtherCATService service) =>
        {
            var error = ValidateAxis(service, axis);
            if (error is not null) return error;

            service.StopMotion(axis);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/axis/{axis:int}/digital-output", async (int axis, DigitalOutputRequest req, EtherCATService service) =>
        {
            var error = ValidateAxis(service, axis);
            if (error is not null) return error;

            await service.SetDigitalOutputAsync(axis, req.Value);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/axis/{axis:int}/read-status", async (int axis, EtherCATService service) =>
        {
            var error = ValidateAxis(service, axis);
            if (error is not null) return error;

            await service.ReadStatusAsync(axis);
            return Results.Ok(new { ok = true });
        });
    }

    private static IResult? ValidateAxis(EtherCATService service, int axis)
    {
        if (!service.IsConnected)
        {
            return Results.BadRequest(new { ok = false, message = "Not connected" });
        }

        if (SingleAxisMode && axis != 0)
        {
            return Results.BadRequest(new { ok = false, message = "Single-axis mode enabled: only axis 0 is allowed" });
        }

        if (axis < 0 || axis >= EtherCATService.AxisCount)
        {
            return Results.BadRequest(new { ok = false, message = $"Invalid axis: {axis}" });
        }

        if (axis >= service.ActiveAxisCount)
        {
            return Results.BadRequest(new { ok = false, message = $"Axis {axis} is not active" });
        }

        return null;
    }
}

public sealed record ConnectRequest(string AdapterName);
public sealed record MoveRequest(int TargetPosition, int Velocity = 10000, bool Relative = false);
public sealed record DigitalOutputRequest(uint Value);

public sealed record AxisStatusDto(
    int Axis,
    bool IsActive,
    ushort Statusword,
    int CurrentPosition,
    int TargetPosition,
    bool IsOperationEnabled,
    bool IsFault,
    ushort ErrorCode,
    string State,
    DateTime LastUpdate,
    int ActualVelocity,
    short ActualTorque,
    uint DigitalInput,
    uint DigitalOutput);