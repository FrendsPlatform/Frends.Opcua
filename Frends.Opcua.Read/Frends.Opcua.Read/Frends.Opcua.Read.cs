using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frends.Opcua.Read.Definitions;
using Frends.Opcua.Read.Enums;
using Frends.Opcua.Read.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Opc.Ua;
using Opc.Ua.Client;

namespace Frends.Opcua.Read;

/// <summary>
/// Task Class for Opcua operations.
/// </summary>
public static class Opcua
{
    private const int ReadBatchSize = 100;

    private static readonly JsonSerializer ValueSerializer = new() { ReferenceLoopHandling = ReferenceLoopHandling.Ignore };

    /// <summary>
    /// Task for reading data from OPCUA Server.
    /// [Documentation](https://tasks.frends.com/tasks/frends-tasks/Frends-Opcua-Read)
    /// </summary>
    /// <param name="input">Essential parameters.</param>
    /// <param name="connection">Connection parameters.</param>
    /// <param name="options">Additional parameters.</param>
    /// <param name="cancellationToken">A cancellation token provided by Frends Platform.</param>
    /// <returns>object { bool Success, string Output, object Error { string Message, Exception AdditionalInfo } }</returns>
    public static async Task<Result> Read(
        [PropertyTab] Input input,
        [PropertyTab] Connection connection,
        [PropertyTab] Options options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);

        try
        {
            ValidationHandler.Run(input, connection, options);

            await using var session = await SessionFactory.CreateAsync(options, connection, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            var collectedNodes = new List<string>();
            var visited = new HashSet<string>();

            if (input.Mode == OpcOperationMode.Browse)
            {
                await BrowseRecursiveAsync(
                session.Session,
                NodeId.Parse(input.StartNodeId),
                collectedNodes,
                visited,
                cancellationToken);
            }
            else
            {
                collectedNodes = input.NodeIds.ToList();
            }

            var resultArray = await ReadNodesAsync(session.Session, collectedNodes, cancellationToken);

            return new Result
            {
                Success = true,
                NodeValues = resultArray,
            };
        }
        catch (ServiceResultException ex)
        {
            return new Exception(CreateOpcUaErrorMessage(ex), ex).Handle(options);
        }
        catch (Exception ex)
        {
            return ErrorHandler.Handle(ex, options);
        }
    }

    private static async Task<JArray> ReadNodesAsync(ISession session, List<string> nodeIds, CancellationToken cancellationToken)
    {
        var resultArray = new JArray();

        for (var startIndex = 0; startIndex < nodeIds.Count; startIndex += ReadBatchSize)
        {
            var batchCount = Math.Min(ReadBatchSize, nodeIds.Count - startIndex);
            var nodesToRead = new List<ReadValueId>();
            for (var i = 0; i < batchCount; i++)
            {
                nodesToRead.Add(new ReadValueId
                {
                    NodeId = NodeId.Parse(nodeIds[startIndex + i]),
                    AttributeId = Opc.Ua.Attributes.Value,
                });
            }

            var response = await session.ReadAsync(
                requestHeader: null,
                maxAge: 0,
                timestampsToReturn: TimestampsToReturn.Source,
                nodesToRead: nodesToRead,
                ct: cancellationToken);

            var dataValues = response.Results;

            for (var i = 0; i < batchCount; i++)
            {
                var dataValue = dataValues[i];
                var statusCode = dataValue.StatusCode;

                var nodeResult = new JObject
                {
                    ["NodeId"] = nodeIds[startIndex + i],
                    ["StatusCode"] = statusCode.ToString(),
                    ["IsSuccess"] = StatusCode.IsGood(statusCode),
                };

                if (StatusCode.IsGood(statusCode))
                {
                    var value = dataValue.WrappedValue.AsBoxedObject();

                    nodeResult["Value"] = value != null
                        ? JToken.FromObject(value is ByteString bytes ? bytes.ToArray() : value, ValueSerializer)
                        : JValue.CreateNull();

                    nodeResult["DataType"] =
                        value?.GetType().Name ?? "null";

                    nodeResult["SourceTimestamp"] =
                        dataValue.SourceTimestamp == DateTime.MinValue
                            ? JValue.CreateNull()
                            : dataValue.SourceTimestamp.ToString("o");
                }
                else
                {
                    nodeResult["Error"] =
                        GetNodeStatusDescription(statusCode);
                }

                resultArray.Add(nodeResult);
            }
        }

        return resultArray;
    }

    private static async Task BrowseRecursiveAsync(
    ISession session,
    NodeId nodeId,
    List<string> collectedNodes,
    ISet<string> visited,
    CancellationToken cancellationToken)
    {
        // Prevent loops (OPC UA can have cyclic references)
        var key = nodeId.ToString();
        if (!visited.Add(key))
            return;

        var browseDescription = new BrowseDescription
        {
            NodeId = nodeId,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
            IncludeSubtypes = true,
            NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable),
            ResultMask = (uint)BrowseResultMask.All,
        };

        var browseResponse = await session.BrowseAsync(
            null,
            null,
            0,
            new List<BrowseDescription> { browseDescription },
            cancellationToken);
        var results = browseResponse.Results;

        if (results.Count == 0 || results[0].References.IsNull)
            return;

        // Accumulate all references, paging through continuation points
        var allReferences = new List<ReferenceDescription>(results[0].References.ToArray());

        var continuationPoint = results[0].ContinuationPoint;
        while (!continuationPoint.IsNull && !continuationPoint.IsEmpty)
        {
            var nextResponse = await session.BrowseNextAsync(
                null,
                false,  // releaseContinuationPoints = false means "give me more"
                new List<ByteString> { continuationPoint },
                cancellationToken);
            var nextResults = nextResponse.Results;

            if (nextResults.Count == 0 || nextResults[0].References.IsNull)
                break;

            allReferences.AddRange(nextResults[0].References.ToArray());
            continuationPoint = nextResults[0].ContinuationPoint;
        }

        foreach (var reference in allReferences)
        {
            var childNodeId = ExpandedNodeId.ToNodeId(
                reference.NodeId,
                session.NamespaceUris);

            if (childNodeId.IsNull)
                continue;

            if (reference.NodeClass == NodeClass.Variable)
                collectedNodes.Add(childNodeId.ToString());

            if (reference.NodeClass == NodeClass.Object || reference.NodeClass == NodeClass.Method)
                await BrowseRecursiveAsync(session, childNodeId, collectedNodes, visited, cancellationToken);
        }
    }

    private static string CreateOpcUaErrorMessage(ServiceResultException ex)
    {
        var code = ex.StatusCode;
        if (code == StatusCodes.BadConnectionClosed) return "Connection to the OPC UA server was closed unexpectedly.";
        if (code == StatusCodes.BadNotConnected) return "Unable to connect to the OPC UA server. Verify the server URL and that the server is reachable.";
        if (code == StatusCodes.BadSecureChannelClosed) return "Secure channel to the OPC UA server was closed.";
        if (code == StatusCodes.BadSecurityChecksFailed) return "OPC UA security validation failed. Verify security mode, security policy, and certificates.";
        if (code == StatusCodes.BadCertificateUntrusted) return "The OPC UA server certificate is not trusted.";
        if (code == StatusCodes.BadIdentityTokenInvalid) return "The OPC UA server rejected the provided authentication token.";
        if (code == StatusCodes.BadIdentityTokenRejected) return "The OPC UA server rejected the provided user identity.";
        if (code == StatusCodes.BadUserAccessDenied) return "Access was denied for the provided credentials.";
        if (code == StatusCodes.BadSessionClosed) return "The OPC UA session was closed unexpectedly.";
        if (code == StatusCodes.BadSessionIdInvalid) return "The OPC UA session is invalid or expired.";
        if (code == StatusCodes.BadNodeIdUnknown) return "One or more provided NodeIds do not exist on the OPC UA server.";
        if (code == StatusCodes.BadTimeout) return "The OPC UA operation timed out.";
        return $"OPC UA error ({ex.StatusCode}): {ex.Message}";
    }

    private static string GetNodeStatusDescription(StatusCode statusCode)
    {
        if (statusCode == StatusCodes.BadNodeIdUnknown) return "The NodeId does not exist on the OPC UA server.";
        if (statusCode == StatusCodes.BadNodeIdInvalid) return "The NodeId format is invalid.";
        if (statusCode == StatusCodes.BadNotReadable) return "The node value is not readable.";
        if (statusCode == StatusCodes.BadUserAccessDenied) return "Access to the node was denied.";
        if (statusCode == StatusCodes.BadWaitingForInitialData) return "The server has not received initial data yet.";
        return $"OPC UA node read failed with status: {statusCode}";
    }
}
