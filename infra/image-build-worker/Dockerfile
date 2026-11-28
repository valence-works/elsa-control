ARG DOCKER_TOOLS_IMAGE
ARG DOTNET_IMAGE
FROM ${DOCKER_TOOLS_IMAGE} AS docker
FROM ${DOTNET_IMAGE}

COPY --from=docker /usr/local/bin/docker /usr/local/bin/docker
COPY --from=docker /usr/local/libexec/docker/cli-plugins/docker-buildx /usr/local/libexec/docker/cli-plugins/docker-buildx
COPY app/ /app/
COPY snapshot/ /opt/elsa-image-build/

ENV ASPNETCORE_URLS=https://+:8443 \
    ImageBuildPilot__EssentialsRecipeDirectory=/opt/elsa-image-build/baseline \
    ImageBuildPilot__ProfileCatalogPath=/opt/elsa-image-build/catalog.json \
    ImageBuildPilot__PackageFeedDirectory=/opt/elsa-image-build/feed \
    ImageBuildPilot__StateDirectory=/var/lib/elsa-image-worker
WORKDIR /app
ENTRYPOINT ["dotnet", "ElsaControl.Api.dll", "--image-build-worker"]
