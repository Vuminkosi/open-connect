# OpenConnect.Navigator.AspNetCore

ASP.NET Core surface for Navigator: HTTP endpoints with session stores and outbox support
(`OpenConnect.Navigator.AspNetCore`, `OpenConnect.Navigator.AspNetCore.Outbox`).

## Install

```bash
dotnet add package OpenConnect.Navigator.AspNetCore
```

Ships `net8.0`, `net9.0`, and `net10.0` assets; `net10.0` is the default for new consumers.

## How to use

```csharp
using OpenConnect.Navigator.AspNetCore;

services.AddOpenConnectNavigator();
app.MapOpenConnectNavigator();
```

`AddOpenConnectNavigator` (`NavigatorServiceCollectionExtensions.cs:10`) registers the
session stores; `MapOpenConnectNavigator` (`NavigatorEndpoints.cs:13`) maps the HTTP
surface. Add `AddDurableNavigatorSessionStore` to adapt an `IDurableNavigatorStore`
for durable sessions, approvals, receipts, and events, and add `AddNavigatorOutboxRelay`
(`Outbox/NavigatorOutboxServiceCollectionExtensions.cs:9`) for reliable delivery.

## Session State, Tours, and Durability

- **Session state machine**: `POST /openconnect/v1/navigator/sessions` and `GET /openconnect/v1/navigator/sessions/{id}` report the session's live `NavigatorSessionState` (`created`, `running`, `awaiting-approval`, `expired`, etc.) validated through `OpenConnect.Navigator.NavigatorSession`. Custom `INavigatorSessionStore` implementations remain source-compatible via default interface members.
- **Tours (`POST /openconnect/v1/navigator/sessions/{id}/tours`)**: Validates the submitted `NavigatorTourPlan`, transitions the session to `running`, stores the accepted tour against the session, appends a privacy-safe `navigator.session.tour-accepted` event visible to the owning tenant and principal via `GET .../events`, and returns `202 Accepted`.
- **Durability check**: In non-development environments, starting with a non-durable `INavigatorSessionStore` (`IsDurable == false`) logs a warning by default, or fails startup when `NavigatorOptions.RequireDurableStore` is set to `true`.

## License

Same terms as the OpenConnect repository.
