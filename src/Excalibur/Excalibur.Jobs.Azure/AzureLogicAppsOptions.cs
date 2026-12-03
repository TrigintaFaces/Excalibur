// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Jobs.Azure;

/// <summary>
/// Configuration options for Azure Logic Apps integration.
/// </summary>
public sealed class AzureLogicAppsOptions
{
	/// <summary>
	/// Gets or sets the name of the Azure resource group containing the Logic Apps.
	/// </summary>
	/// <value> The resource group name. </value>
	public string? ResourceGroupName { get; set; }

	/// <summary>
	/// Gets or sets the Azure subscription ID.
	/// </summary>
	/// <value> The subscription ID. </value>
	public string? SubscriptionId { get; set; }

	/// <summary>
	/// Gets or sets the Azure location for Logic Apps.
	/// </summary>
	/// <value> The Azure region name, for example "eastus" or "westeurope". Defaults to "eastus". </value>
	public string Location { get; set; } = "eastus";

	/// <summary>
	/// Gets or sets the HTTP endpoint that Logic Apps will call to execute jobs.
	/// </summary>
	/// <value> The job execution endpoint URL. </value>
	public string? JobExecutionEndpoint { get; set; }

	/// <summary>
	/// Gets or sets the Azure resource tags applied to every Logic App workflow this provider creates.
	/// </summary>
	/// <remarks>
	/// The tags are sent each time a job is scheduled. Scheduling a job that already has a workflow replaces
	/// the workflow's tags with this set.
	/// </remarks>
	/// <value> The resource tags. Defaults to none. </value>
	public Dictionary<string, string> Tags { get; set; } = [];
}
