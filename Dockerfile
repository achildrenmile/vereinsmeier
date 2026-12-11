# syntax=docker/dockerfile:1
# Tesseract OCR (Apache-2.0) with German and English language data for receipt recognition.
# The runtime image is chiseled (no shell, no apt), so the binary, its data and the shared libraries
# it needs are collected here and copied over. Libraries the runtime image already has are skipped.
# Must match the Ubuntu release of the runtime image (noble = 24.04): the libraries are copied over.
FROM ubuntu:24.04 AS ocr
COPY --from=mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra /usr/lib/ /runtime/usr/lib/
RUN apt-get update \
 && apt-get install -y --no-install-recommends tesseract-ocr tesseract-ocr-deu tesseract-ocr-eng \
 && mkdir -p /out/usr/bin /out/usr/share/tesseract-ocr \
 && cp /usr/bin/tesseract /out/usr/bin/ \
 && cp -r /usr/share/tesseract-ocr/. /out/usr/share/tesseract-ocr/ \
 && rm -f /out/usr/share/tesseract-ocr/*/tessdata/osd.traineddata \
 && ldd /usr/bin/tesseract | awk '/=> \// { print $3 }' | while read -r lib; do \
      dir="$(dirname "$(readlink -f "$lib")")"; name="$(basename "$lib")"; \
      if [ -e "/runtime$dir/$name" ]; then continue; fi; \
      mkdir -p "/out$dir" && cp -L "$lib" "/out$dir/$name"; \
    done \
 && rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Vereinsmeier.slnx ./
COPY src/ src/
RUN dotnet publish src/Vereinsmeier.Api/Vereinsmeier.Api.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
WORKDIR /app
COPY --from=ocr /out/ /
COPY --from=build /app .
# OCR writes its temporary image to TMPDIR; with a read-only root file system mount a writable /tmp (emptyDir).
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    TESSDATA_PREFIX=/usr/share/tesseract-ocr/5/tessdata \
    Receipts__Ocr__Enabled=true
EXPOSE 8080
USER 1654
ENTRYPOINT ["dotnet", "Vereinsmeier.Api.dll"]
