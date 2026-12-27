using System.Reflection;
using Temporalio.Client;
using Temporalio.Client.Interceptors;
using Temporalio.Exceptions;

namespace ControlPlane.Api.Tests.Infrastructure;

/// <summary>
/// DispatchProxy-based fake <see cref="ITemporalClient"/> for endpoint and reconciler tests.
/// Simulates per-workflow Temporal states:
/// <see cref="NotFoundWorkflowIds"/> → RpcException(NotFound) on describe,
/// <see cref="FaultWorkflowIds"/> → RpcException(Unavailable) (transient failure),
/// <see cref="RunningWorkflowIds"/> → Running execution description, anything else → Completed.
/// </summary>
public class FakeTemporalClientProxy : DispatchProxy
{
    private FakeOutboundInterceptor _interceptor = null!;
    public HashSet<string> NotFoundWorkflowIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> FaultWorkflowIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RunningWorkflowIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> TerminatedWorkflowIds { get; } = new();

    public static ITemporalClient Create(out FakeTemporalClientProxy state)
    {
        var proxy = Create<ITemporalClient, FakeTemporalClientProxy>();
        state = (FakeTemporalClientProxy)(object)proxy;
        state._interceptor = new FakeOutboundInterceptor(state);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod?.Name ?? "";
        if (name == "get_OutboundInterceptor")
        {
            return _interceptor;
        }

        if (name == nameof(ITemporalClient.GetWorkflowHandle) && args?.Length >= 1)
        {
            var workflowId = args[0]?.ToString() ?? "";
            var returnType = targetMethod!.ReturnType;
            return Activator.CreateInstance(
                returnType,
                (ITemporalClient)(object)this,
                workflowId,
                null,
                null,
                null)!;
        }

        if (name == nameof(ITemporalClient.ListWorkflowsAsync))
        {
            return EmptyAsyncEnumerable();
        }

        throw new NotSupportedException($"Unexpected ITemporalClient call: {name}");
    }

    private static async IAsyncEnumerable<WorkflowExecution> EmptyAsyncEnumerable()
    {
        await Task.CompletedTask;
        yield break;
    }

    private class FakeOutboundInterceptor : ClientOutboundInterceptor
    {
        private readonly FakeTemporalClientProxy _owner;

        public FakeOutboundInterceptor(FakeTemporalClientProxy owner)
            : base(null!)
        {
            _owner = owner;
        }

        public override async Task<WorkflowExecutionDescription> DescribeWorkflowAsync(DescribeWorkflowInput input)
        {
            if (_owner.FaultWorkflowIds.Contains(input.Id))
            {
                throw new RpcException(RpcException.StatusCode.Unavailable, "Temporal temporarily unavailable", Array.Empty<byte>());
            }

            if (_owner.NotFoundWorkflowIds.Contains(input.Id))
            {
                throw new RpcException(RpcException.StatusCode.NotFound, "Workflow not found", Array.Empty<byte>());
            }

            var raw = new Temporalio.Api.WorkflowService.V1.DescribeWorkflowExecutionResponse
            {
                WorkflowExecutionInfo = new Temporalio.Api.Workflow.V1.WorkflowExecutionInfo
                {
                    Execution = new Temporalio.Api.Common.V1.WorkflowExecution
                    {
                        WorkflowId = input.Id,
                        RunId = "run-1"
                    },
                    Status = _owner.RunningWorkflowIds.Contains(input.Id)
                        ? Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Running
                        : Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Completed
                }
            };
            var fromProto = typeof(WorkflowExecutionDescription).GetMethod(
                "FromProtoAsync",
                BindingFlags.NonPublic | BindingFlags.Static)!;
            return await (Task<WorkflowExecutionDescription>)fromProto.Invoke(
                null,
                new object[] { raw, Temporalio.Converters.DataConverter.Default })!;
        }

        public override Task<TResult> QueryWorkflowAsync<TResult>(QueryWorkflowInput input)
        {
            throw new RpcException(RpcException.StatusCode.FailedPrecondition, "Query unavailable", Array.Empty<byte>());
        }

        public override Task TerminateWorkflowAsync(TerminateWorkflowInput input)
        {
            _owner.TerminatedWorkflowIds.Add(input.Id);
            _owner.RunningWorkflowIds.Remove(input.Id);
            return Task.CompletedTask;
        }
    }
}