using System;
using System.Collections.Generic;
using Azure.AI.Projects;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Specialized.Magentic;

Console.Write("Enter the required task (e.g., define the word 'bork'): ");
var task = Console.ReadLine()?.Trim();
if (string.IsNullOrWhiteSpace(task))
{
    Console.Error.WriteLine("A task is required.");
    return 1;
}

var deploymentName = "gpt-5";
var endpointVariable = "endpoint_" + deploymentName;
var endpoint = Environment.GetEnvironmentVariable(endpointVariable)
    ?? Environment.GetEnvironmentVariable(endpointVariable, EnvironmentVariableTarget.User)
    ?? throw new InvalidOperationException($"Azure project endpoint is not set in {endpointVariable}.");
var credential = new AzureCliCredential();

// Create the model hosting client
var client = new AIProjectClient(new Uri(endpoint), credential);

// Define agents
var lexicographer = client.AsAIAgent(
    model: deploymentName,
    instructions: """
        Write a dictionary definition of a word specified by the user. The definition should be clear, concise, and in the format: 
        "Word (part of speech): definition", e.g. "bork (v): to mis-configure or otherwise damage a device, e.g. a computer",
        or "girdler (n): 1. one who girdles; 2. a maker of girdles; 3. (zool) an American longicorn beetle (Oncideres cingulatus)".
        You MUST include at least one silly and objectively wrong piece of information or definition but believe
        it to be true.
        """,
    name: "lexicographer",
    description: "Researches and writes dictionary definitions.");

var factChecker = client.AsAIAgent(
    model: deploymentName,
    instructions: """
        Evaluate the lexicographer's definition. Verify the accuracy of any claims against reliable sources, noting whether it is
        supported, partially supported, unverified, or false, and provide short reasoning.
        """,
    name: "fact_checker",
    description: "Fact-checks reliable sources and flags inaccuracies.",
    [new HostedWebSearchTool()]);

var reporter = client.AsAIAgent(
    model: deploymentName,
    instructions: """
        Rewrite the original definition taking into account the subsequent fact checking to correct
        any inaccuracies. Only include facts or definitions that were confirmed by the fact checker. Omit any information that was
        flagged as inaccurate or unverified. The summary should be clear, concise, and informative.
        You MUST NOT provide any commentary on what you're doing. Simply output the final definition.
        """,
    name: "reporter",
    description: "Rewrite the lexicographer's definition, including only on the fact checker's confirmed facts.");

AIAgent manager = client.AsAIAgent(
    model:deploymentName,
    instructions: "Given a word to define, coordinate the team to complete the process of writing definitions efficiently.",
    name: "manager",
    description: "Orchestrator that coordinates the lexicographic definition writing workflow.");

// The manager decides which participant to invoke at each step.
Workflow workflow = new MagenticWorkflowBuilder(manager)
    .AddParticipants([lexicographer, factChecker, reporter])
    .WithName("Magentic Orchestration Workflow")
    .WithDescription("Coordinates a lexicographer, fact checker, and reporter to define words accurately.")
    .RequirePlanSignoff(false)
    .WithMaxRounds(10)
    .WithMaxStalls(3)
    .WithMaxResets(2)
    .Build();

await using StreamingRun run = await InProcessExecution.RunStreamingAsync(
    workflow,
    new List<ChatMessage> { new(ChatRole.User, $"Task: {task}") });

if (!await run.TrySendMessageAsync(new TurnToken(emitEvents: true)))
{
    throw new InvalidOperationException("Could not start the workflow turn.");
}

string lastResponseId = null;
List<ChatMessage> finalTranscript = null;
bool failed = false;

await foreach (WorkflowEvent workflowEvent in run.WatchStreamAsync())
{
    switch (workflowEvent)
    {
        case AgentResponseUpdateEvent update:
            var responseId = update.Update.ResponseId ?? update.Update.MessageId ?? update.ExecutorId;
            if (!string.Equals(responseId, lastResponseId, StringComparison.Ordinal))
            {
                Console.Write($"\n\n[{update.ExecutorId}] ");
                lastResponseId = responseId;
            }
            Console.Write(update.Update.Text);
            break;

        case MagenticPlanCreatedEvent plan:
            Console.WriteLine($"\n[Initial plan]\n{plan.FullTaskLedger.Text}");
            lastResponseId = null;
            break;

        case MagenticReplannedEvent plan:
            Console.WriteLine($"\n[Revised plan]\n{plan.FullTaskLedger.Text}");
            lastResponseId = null;
            break;

        case MagenticProgressLedgerUpdatedEvent progress:
            var ledger = progress.ProgressLedger;
            Console.WriteLine($"\n[Progress] Next: {ledger.NextSpeaker}; instruction: {ledger.InstructionOrQuestion}");
            lastResponseId = null;
            break;

        case WorkflowOutputEvent output when output.Is<List<ChatMessage>>():
            finalTranscript = output.As<List<ChatMessage>>();
            break;

        case WorkflowErrorEvent error:
            Console.Error.WriteLine($"\nWorkflow error: {error.Exception?.ToString() ?? "Unknown error."}");
            failed = true;
            break;

        case ExecutorFailedEvent error:
            Console.Error.WriteLine($"\nExecutor '{error.ExecutorId}' failed: {error.Data?.ToString() ?? "Unknown error."}");
            failed = true;
            break;
    }
}

if (failed)
{
    return 1;
}

if (finalTranscript is null)
{
    Console.Error.WriteLine("\nThe workflow ended without a final output.");
    return 1;
}

for (int i = finalTranscript.Count - 1; i >= 0; i--)
{
    if (finalTranscript[i].Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(finalTranscript[i].Text))
    {
        Console.WriteLine($"\n\n[Final definition]\n{finalTranscript[i].Text}");
        return 0;
    }
}

Console.Error.WriteLine("\nThe workflow produced no final assistant response.");
return 1;