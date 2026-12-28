# ERP integration hub

Takes orders from online stores and creates them in an ERP. No order is lost when something is down, and no order is created twice, even when the ERP saves it and the answer never arrives.

See it work with a fake ERP that breaks on purpose. You only need Docker:

```bash
git clone https://github.com/heliofilho2/erp-integration-hub.git
cd erp-integration-hub
docker compose run --rm --build demo
```

Part of what it prints:

```text
3. The ERP saves the order, but its answer gets lost
   17:29:21.259  received
   17:29:21.498  queued
   17:29:21.538  attempt_failed     An error occurred while sending the request.
   17:29:22.555  already_in_erp     ERP document 3
   OK   the order is delivered
   OK   the ERP has 1 copy of it
```

While it is up, RabbitMQ's page is at <http://localhost:15672> (user `hub`, password `local-only`).

When you are done, `docker compose down` removes everything.

## How it works

```mermaid
flowchart LR
    S[Store] -->|signed webhook| H[Webhook endpoint]
    H -->|one transaction| P[(Postgres<br/>order + outbox)]
    P --> O[Outbox publisher] -->|confirmed| Q[[RabbitMQ]]
    Q --> W[Delivery worker] -->|1. look for it<br/>2. create it| E[ERP]
    W -->|failed: wait longer each time| Q
    Q -->|too many failures| D[[Dead queue]] --> X[Order marked as dead]
    X -->|someone replays it| P
```

| What goes wrong | What happens |
|---|---|
| The store sends the same order again | It gets the same id back, and nothing else happens |
| The store reuses an id with different content | `409`, and the first order stays as it was |
| RabbitMQ is down | The webhook still answers. The order waits in Postgres |
| The ERP is down | The order is tried again, with a longer wait each time |
| The ERP saves the order but the answer is lost | The next attempt finds it there and only records the number |
| The ERP refuses the order | It is not tried again. The reason is in the order's history |
| All attempts fail | The order is listed as dead until someone replays it |
| The hub restarts in the middle | The order is picked up again |

Each row has a test, and the tests use a real Postgres and a real RabbitMQ.

## Endpoints

| Endpoint | Use |
|---|---|
| `POST /webhooks/{store}/orders` | Receives an order. Needs `X-Timestamp` and `X-Signature` |
| `GET /orders/{id}` | Status and full history of an order |
| `GET /orders?status=dead` | The oldest 100 orders with that status |
| `POST /orders/{id}/replay` | Sends a dead order again |

The signature is the hex HMAC-SHA256 of `timestamp.body`, with the store's secret, and is good for five minutes. The `/orders` endpoints need the `X-Api-Key` header.

## Decisions

- **Look before you write.** A timeout does not say whether the ERP saved the order. SAP Business One accepts two orders with the same customer reference, so the hub sends `store:order` as that reference and searches for it before each attempt. It costs one extra request per order.
- **The database decides what is a duplicate.** A unique constraint handles 30 equal webhooks at once. A check in the code would let some through.
- **An outbox, because two systems cannot share a transaction.** Saving the order and then publishing can fail between the two steps. Here the order and the note to deliver it are saved together, and the note is only deleted after RabbitMQ confirms.
- **Messages may repeat, deliveries may not.** The message only carries the order id. The worker locks the order's row, so a second copy waits and then sees that the work is done.
- **RabbitMQ does the waiting.** Since version 4.3, quorum queues hold a rejected message and make each wait longer. Before that, it took a chain of extra queues.
- **RabbitMQ is not strictly needed.** At this size, Postgres alone could be the queue. It is here because I wanted to show how the two fit together, and because delivery workers can then grow apart from the database.
- **No messaging framework.** The point is to show the mechanism, so it uses the official client directly.

## Limits

- It was tested with the fake ERP in this repository, not with a real SAP. A real Service Layer also needs a login, which is not here.
- One gap remains. If an ERP call times out on our side but is still running there, the next search may come too early and miss it. Keep `RetryMin` well above the longest time the ERP takes to save an order. A unique rule in the ERP would close the gap for good.
- An order's row stays locked, with one database connection, while the ERP answers. `Parallel` limits how many.
- Changing the retry settings on an existing queue makes RabbitMQ refuse the connection. Use a new queue name, or move those settings to a policy.
- It only creates orders. Changes and cancellations are not covered.

## Settings

Environment variables, with `Hub__` in front:

| Name | Default | |
|---|---|---|
| `Postgres`, `RabbitMq`, `ErpUrl` | | Addresses. `ErpUrl` ends in `/` |
| `ApiKey` | | At least 16 characters |
| `Stores__{name}` | | The secret of each store, at least 16 characters. Avoid hyphens in the name: some shells drop such variables |
| `Attempts` | 20 | |
| `RetryMin`, `RetryMax` | 30 s, 10 min | The wait grows by `RetryMin` each time, up to `RetryMax` |
| `ErpTimeout` | 10 s | |
| `Parallel` | 8 | Deliveries at the same time |

## Tests

With Docker running and the .NET 10 SDK installed:

```bash
dotnet test --project tests/ErpHub.Tests
```

## License

[MIT](LICENSE). The data is made up. SAP and SAP Business One are trademarks of SAP SE, which has no connection with this project.
