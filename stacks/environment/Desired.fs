/// What an environment stack should hold (D82–D88): pure data and pure functions, so every rule here is
/// unit-tested; Program.fs only turns it into resources.
module Platform.Environment.Desired

open FsToolkit.ErrorHandling

/// An IPv4 range.
type Cidr = { first: uint32; prefix: int }

module Cidr =
    let private octets (address: string) =
        match address.Split '.' |> Array.map System.Byte.TryParse with
        | [| (true, a); (true, b); (true, c); (true, d) |] ->
            Some((uint32 a <<< 24) ||| (uint32 b <<< 16) ||| (uint32 c <<< 8) ||| uint32 d)
        | _ -> None

    let parse (text: string) : Result<Cidr, string> =
        match text.Split '/' with
        | [| address; prefix |] ->
            match octets address, System.Int32.TryParse prefix with
            | Some first, (true, bits) when bits >= 0 && bits <= 32 -> Ok { first = first; prefix = bits }
            | _ -> Error $"'{text}' is not an IPv4 range"
        | _ -> Error $"'{text}' is not an IPv4 range (a.b.c.d/n)"

    let private last (c: Cidr) =
        c.first
        + (if c.prefix = 0 then
               System.UInt32.MaxValue
           else
               (1u <<< (32 - c.prefix)) - 1u)

    let contains (outer: Cidr) (inner: Cidr) =
        inner.first >= outer.first && last inner <= last outer

    let overlaps (a: Cidr) (b: Cidr) = a.first <= last b && b.first <= last a

/// An environment's network (D70, D86): the VNet, the AKS nodes' subnet and the database's.
type Network =
    {
        vnet: string
        nodes: string
        database: string
    }

module Network =
    let parse (vnet: string) (nodes: string) (database: string) : Result<Network, string list> =
        match Cidr.parse vnet, Cidr.parse nodes, Cidr.parse database with
        | Ok v, Ok n, Ok d ->
            let problems =
                [
                    if not (Cidr.contains v n) then
                        $"nodes {nodes} isn't inside the VNet {vnet}"
                    if not (Cidr.contains v d) then
                        $"database {database} isn't inside the VNet {vnet}"
                    if Cidr.overlaps n d then
                        $"nodes {nodes} and database {database} overlap"
                ]

            if List.isEmpty problems then
                Ok
                    {
                        vnet = vnet
                        nodes = nodes
                        database = database
                    }
            else
                Error problems
        | v, n, d ->
            Error(
                [ v; n; d ]
                |> List.choose (function
                    | Error e -> Some e
                    | Ok _ -> None)
            )

module Cluster =
    let private template =
        System.IO.File.ReadAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, "kubeconfig.yaml"))

    /// CI's kubeconfig: the cluster's address and CA, and kubelogin for the sign-in (kubeconfig.yaml).
    let kubeconfig (server: string) (ca: string) =
        template.Replace("@server@", server).Replace("@ca@", ca)

/// Built-in roles the environment's own identities get.
module AzureRole =
    /// Container Registry Repository Reader: pull. Our registry uses repository permissions (ABAC), which ignore
    /// AcrPull (Microsoft's ACR ABAC docs).
    let registryReader = "b93aa761-3e63-49ed-ac28-beffa264f7ac"
    let networkContributor = "4d97b98b-1d4f-4787-a291-c67834d212e7"

/// An environment's resource names, all derived from its name.
type Names =
    {
        group: string
        nodeGroup: string
        cluster: string
        clusterIdentity: string
        /// Postgres servers are `<databasePrefix>-<app>-<database>-<environment>`: one per app database (D85).
        databasePrefix: string
        databaseAdmin: string
        databaseZone: string
        eventHubs: string
    }

module Names =
    /// `prefix` makes the database's and the Event Hubs namespace's names globally unique.
    let forEnvironment (prefix: string) (environment: string) =
        {
            group = $"rg-{environment}"
            nodeGroup = $"rg-{environment}-nodes"
            cluster = $"aks-{environment}"
            clusterIdentity = $"id-aks-{environment}"
            databasePrefix = $"psql-{prefix}"
            databaseAdmin = $"id-db-admin-{environment}"
            databaseZone = $"{environment}.private.postgres.database.azure.com"
            eventHubs = $"evhns-{prefix}-{environment}"
        }

/// What every part of an environment stack shares: which environment, its names, and where it lives (Program.fs
/// reads them from its config and CI's environment).
type Stack =
    {
        environment: string
        names: Names
        subscription: string
        tenantId: string
    }

module Stack =
    /// A built-in role's id in the subscription.
    let role (stack: Stack) (id: string) =
        $"{stack.subscription}/providers/Microsoft.Authorization/roleDefinitions/{id}"

/// A Postgres server's tier follows from its size's family: B Burstable, D General Purpose, E Memory Optimized.
type PostgresTier =
    | Burstable
    | GeneralPurpose
    | MemoryOptimized

module PostgresTier =
    let private families =
        [
            "Standard_B", Burstable
            "Standard_D", GeneralPurpose
            "Standard_E", MemoryOptimized
        ]

    let ofSize (size: string) : Result<PostgresTier, string> =
        families
        |> List.tryFind (fst >> size.StartsWith)
        |> Option.map snd
        |> Result.requireSome $"environment:postgresSku: '{size}' isn't a Standard_B, Standard_D or Standard_E size"

/// The server's settings the platform owns (D92, D93), applied one at a time: Azure refuses parallel changes.
module ServerSettings =
    /// Azure preloads pg_stat_statements by default; pgaudit joins it. Read only when Postgres starts, so a change
    /// needs a restart.
    let preload = "pg_stat_statements,pgaudit"

    /// pgaudit logs role and privilege changes and DDL, each class named (Azure takes no `-class`); every
    /// connection and disconnection is logged, failed sign-ins included.
    let all =
        [
            "azure.extensions", "PGAUDIT"
            "shared_preload_libraries", preload
            "pgaudit.log", "ROLE,DDL"
            "log_connections", "on"
            "log_disconnections", "on"
        ]

/// Azure's own signals for our telemetry (D97): to the environment's Event Hubs namespace, which Alloy reads into
/// Loki in Phase 5.
module Telemetry =
    /// The subscription's Activity Log, all of it; Defender's alerts come as "Security".
    let activityLog =
        [
            "Administrative"
            "Security"
            "ServiceHealth"
            "Alert"
            "Recommendation"
            "Policy"
            "Autoscale"
            "ResourceHealth"
        ]

/// An app's database (D69, D85) on a server of its own, as locally (one container per database), and the
/// service that uses it.
type AppDatabase =
    {
        name: string
        app: string
        service: string
    }

module AppDatabase =
    /// The app database's own server, e.g. psql-ulberg-todo-todo-dev: never shared with another app (D85).
    let server (names: Names) (environment: string) (d: AppDatabase) =
        $"{names.databasePrefix}-{d.app}-{d.name}-{environment}"

    /// The service's workload identity, which the database knows by this name.
    let identity (environment: string) (d: AppDatabase) = $"id-{d.app}-{d.service}-{environment}"

    /// The Kubernetes service account the service runs as (the renderer's, Phase 4): namespace = app.
    let serviceAccount (d: AppDatabase) =
        $"system:serviceaccount:{d.app}:{d.service}"

    /// The database's SQL (database/roles.sql, database/azure.sql) filled in for the app.
    let fill (environment: string) (d: AppDatabase) (sql: string) =
        sql.Replace("@db@", d.name).Replace("@backend@", identity environment d)
