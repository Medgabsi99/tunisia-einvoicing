# Tunisia E-Invoicing (El Fatoora / TTN)

ASP.NET Core (.NET 10) Modular Monolith implementation for Tunisian e-invoicing compliance, adhering to Decree n° 2016-1066, Law 2015-53 art. 22, and Code de la TVA art. 18.

## Getting Started

### Prerequisites
- Docker Engine & Docker Compose
- .NET 10 SDK (for local development)

### Running with Docker Compose

1. Copy `.env.example` to `docker/.env`:
   ```bash
   cp .env.example docker/.env
   ```
2. Open `docker/.env` and set a strong password for `POSTGRES_PASSWORD`:
   ```env
   POSTGRES_PASSWORD=your_secure_password_here
   ```
3. To apply initial database migrations in Development, set `APPLY_MIGRATIONS=true` once in `docker/.env`:
   ```env
   APPLY_MIGRATIONS=true
   ```
4. Start the stack with Docker Compose:
   ```bash
   docker compose -f docker/docker-compose.yml up --build
   ```

The API service will start on `http://localhost:8080`.
- Liveness check: `http://localhost:8080/health/live`
- Readiness check: `http://localhost:8080/health/ready`
- Root status: `http://localhost:8080/`
