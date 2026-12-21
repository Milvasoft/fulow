# dbt runner image for DbtRunJob (ContainerWorker), for the adapters dbt Labs publishes no image of.
#
# SQL Server, Azure Synapse and Microsoft Fabric talk to the database through the Microsoft ODBC Driver 18, which this image
# installs; Databricks, ClickHouse and DuckDB need only their pip package.
#
#   docker build -f build/dbt/Dockerfile --build-arg DBT_ADAPTER=dbt-fabric -t registry.example.com/dbt-fabric:1.9 build/dbt
#   docker build -f build/dbt/Dockerfile --build-arg DBT_ADAPTER=dbt-synapse -t registry.example.com/dbt-synapse:1.9 build/dbt
#   docker build -f build/dbt/Dockerfile --build-arg DBT_ADAPTER=dbt-sqlserver -t registry.example.com/dbt-sqlserver:1.9 build/dbt
#   docker build -f build/dbt/Dockerfile --build-arg DBT_ADAPTER=dbt-databricks -t registry.example.com/dbt-databricks:1.9 build/dbt
#
# Then name the image for its adapter in the ContainerWorker settings, e.g. ContainerWorker__Dbt__Images__fabric=registry.example.com/dbt-fabric:1.9
FROM python:3.12-slim-bookworm

ARG DBT_ADAPTER=dbt-fabric
ARG DBT_ADAPTER_VERSION=
ARG ODBC=auto

ENV PYTHONDONTWRITEBYTECODE=1 \
    PIP_NO_CACHE_DIR=1 \
    DBT_SEND_ANONYMOUS_USAGE_STATS=false

# git clones the project; the ODBC driver is installed for the Microsoft adapters (or with ODBC=yes)
RUN set -eux; \
    apt-get update; \
    apt-get install -y --no-install-recommends git ca-certificates curl gnupg; \
    case "$DBT_ADAPTER" in dbt-sqlserver|dbt-synapse|dbt-fabric) need_odbc=yes ;; *) need_odbc="$ODBC" ;; esac; \
    if [ "$need_odbc" = "yes" ]; then \
      curl -fsSL https://packages.microsoft.com/keys/microsoft.asc | gpg --dearmor -o /usr/share/keyrings/microsoft-prod.gpg; \
      echo "deb [arch=amd64,arm64 signed-by=/usr/share/keyrings/microsoft-prod.gpg] https://packages.microsoft.com/debian/12/prod bookworm main" > /etc/apt/sources.list.d/mssql-release.list; \
      apt-get update; \
      ACCEPT_EULA=Y apt-get install -y --no-install-recommends msodbcsql18 unixodbc; \
    fi; \
    apt-get purge -y --auto-remove gnupg; \
    rm -rf /var/lib/apt/lists/*

RUN pip install --upgrade pip && \
    if [ -n "$DBT_ADAPTER_VERSION" ]; then pip install "$DBT_ADAPTER==$DBT_ADAPTER_VERSION"; else pip install "$DBT_ADAPTER"; fi && \
    dbt --version

RUN useradd --create-home --uid 1000 dbt
USER dbt
WORKDIR /home/dbt

ENTRYPOINT ["dbt"]
