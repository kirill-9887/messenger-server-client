# Client-server protected messenger

## Messenger Server

## Requirements

* [Docker Desktop](https://docker.com) (or Docker Engine + Docker Compose v2)

## Getting Started

Before running the project for the first time, copy the `.env.example` template to `.env` in the root directory (next to `docker-compose.yml`) and fill in your credentials:

```bash
cp .env.example .env
```

## Common Commands

Run all commands from the directory containing `docker-compose.yml`.

### Build and Start

* **First run or after code changes** (rebuilds the image and starts containers in the background):
  ```bash
  docker compose up -d --build
  ```

* **Standard start** (starts existing containers without rebuilding):
  ```bash
  docker compose up -d
  ```

### Stop and Remove

* **Stop containers** (preserves containers, database data, and message queues):
  ```bash
  docker compose stop
  ```

* **Stop and remove containers and network** (preserves data stored in `volumes`):
  ```bash
  docker compose down
  ```

* **Full cleanup including all data** (removes containers, network, and `volumes` — database and message queues):
  ```bash
  docker compose down -v
  ```

### Monitoring

* **Check container status and health (`healthy`):**
  ```bash
  docker compose ps
  ```

* **Follow logs for all services in real time:**
  ```bash
  docker compose logs -f
  ```

* **Follow logs for the backend server only:**
  ```bash
  docker compose logs -f messenger.server
  ```

* **Restart a single service**
  ```bash
  docker compose restart messenger.server
  ```

## Services and Ports

Once running, the services are available locally at the following endpoints:

* **gRPC Server API:** `http://localhost:52029` (runs over HTTP/2 without TLS)
* **PostgreSQL:** `localhost:5432` (database name, user, and password from `.env`)
* **RabbitMQ Management UI:** [http://localhost:15672](http://localhost:15672) (credentials from `.env`)
* **RabbitMQ Broker:** `localhost:5672`