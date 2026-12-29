# Foundry SQL Container App — Logistics AI Demo

A demo scenario that combines:

- **Azure AI Foundry** Hub + Project with GPT-5.4-mini deployment
- **Azure Container Apps** hosting a .NET 10 Razor Pages logistics dashboard
- **Azure SQL** Basic (5 DTUs) with managed identity auth
- **Azure Container Registry** for private image storage
- **Application Insights** + Log Analytics for observability

All authentication uses **Managed Identity** — no connection strings, no secrets.

---

## Architecture

```
User → Container App (HTTPS)
         ├── SQL Server (token auth via MI)    — shipments, routes, exceptions
         └── AI Foundry Project (MI)           — natural language query
```

---

## What Gets Deployed

| Resource | SKU |
|---|---|
| Log Analytics Workspace | PerGB2018 |
| Application Insights | Web |
| Storage Account | Standard_LRS |
| Azure Container Registry | Standard |
| AI Foundry (AIServices) | S0 — swedencentral |
| GPT-5.4-mini deployment | Global Standard 30K TPM |
| Azure SQL Server | (AAD-only) |
| Azure SQL Database | Basic, 5 DTUs |
| Container Apps Environment | Consumption |
| Container App | 0.5 vCPU / 1Gi, scale 0-5 |

---

## Prerequisites

- [Azure Developer CLI (azd)](https://aka.ms/azd) and Azure CLI (`az`)
- Docker Desktop (for local image build)
- .NET 10 SDK
- Azure subscription with Contributor + User Access Administrator
- A user account able to assign roles and configure SQL, signed in to both `azd` and `az` with the same subscription and identity
- The public IPv4 address of the machine running the SQL bootstrap

---

## Deploy

```bash
azd auth login
az login
azd env new logistics-demo
azd env set AZURE_LOCATION eastus2
azd env set AZURE_SQL_ADMIN_IP <your-public-ipv4-address>
azd up
```

The postprovision hook temporarily adds the supplied IP to the SQL firewall, creates a database user for the Container App managed identity, grants data and schema roles, and removes the temporary rule. If cleanup fails, remove the named `Bootstrap-...` rule manually. The app creates and seeds its schema on startup; unavailable SQL now causes startup or requests to fail rather than displaying fabricated data. Allow time for identity and firewall propagation.

The Container App environment uses dynamic outbound IPs, so this demo retains SQL's **Allow Azure services** firewall rule. This permits network connections from resources in any Azure subscription, not only yours; SQL authentication still applies. Use private networking and remove this broad rule before production. The web app has no user authentication and should not be exposed to untrusted users.

The GlobalStandard model may process data outside the resource region; model availability and quota vary by subscription and region.

---

## Demo Flow

1. Open the deployed URL (printed by `azd up`)
2. The dashboard shows 5 seed shipments with statuses: In Transit, Delayed, Delivered
3. Two active exceptions are shown in the exceptions table
4. Type a question in the AI assistant box, e.g.:
   - *"Which shipments are at risk of missing delivery?"*
   - *"Summarise the current exceptions and their impact"*
5. GPT-5.4-mini responds with logistics context built from the live SQL data

---

## Project Structure

```
infra/                         Bicep IaC (AVM modules)
  main.bicep                   Orchestration — 5-phase deployment
  main.bicepparam              azd-wired parameters
  modules/
    monitoring.bicep           Log Analytics + App Insights
    storage.bicep              Storage for AI Foundry
    sql.bicep                  SQL Server + Basic DB
    container-registry.bicep   ACR Standard
    ai-foundry.bicep           AI Foundry Hub + Project + GPT-5.4-mini
    container-apps.bicep       CAE + Container App
    role-assignments.bicep     All RBAC bindings

src/LogisticsApp/              .NET 10 Razor Pages webapp
  Models/LogisticsModels.cs    Shipment, Route, ShipmentException
  Services/LogisticsDbService.cs  SQL access (MI auth + seeding)
  Services/AiFoundryService.cs    AI Foundry chat inference
  Pages/Index.cshtml(.cs)      Dashboard + inline AI query
  Dockerfile                   Multi-stage build, port 8080
```

---

## Local Development

```bash
cd src/LogisticsApp
dotnet run
```

Local execution requires `SQL_SERVER`, `SQL_DATABASE`, a SQL firewall rule for your machine, and an Entra identity authorized in the database. Configure `AI_FOUNDRY_ENDPOINT` for AI features. The postprovision hook removes its temporary SQL firewall rule, so local access needs a separate, explicitly managed rule.

---

## Tear Down

```bash
azd down --purge
```
