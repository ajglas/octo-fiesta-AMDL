### Apple Music catalog and downloads
The Apple Music provider relies on an external service running the [AMDL](https://github.com/AMDL-Web/apple-music-downloader) server. Once authenticated in its WebUI, configure the options below:

Set `MUSIC_SERVICE=AppleMusic` and `APPLE_MUSIC_STOREFRONT` (for example `us`).
Octo-Fiesta uses Apple's public iTunes Search and Lookup APIs for catalog search and metadata;
they do not require an Apple developer token. Downloads are submitted
to the adjacent Apple Music Downloader service through `APPLE_MUSIC_DOWNLOADER_URL`.
These public endpoints may throttle requests.
The AMDL download output directory must be mounted at the same path in Octo-Fiesta so
the completed audio can enter Octo-Fiesta's normal tagging and library registration
pipeline. Both services must use compatible storefronts. This provider currently
supports song and album catalog metadata; artist discovery, Apple playlists, and direct
Apple Music streaming are not implemented.


## Documentation

Full documentation is available in the [Wiki](https://github.com/V1ck3s/octo-fiesta/wiki):

- [Installation](https://github.com/V1ck3s/octo-fiesta/wiki/Installation)
- [Configuration](https://github.com/V1ck3s/octo-fiesta/wiki/Configuration)
- [Compatible Clients](https://github.com/V1ck3s/octo-fiesta/wiki/Compatible-Clients)
- [Supported Music Providers](https://github.com/V1ck3s/octo-fiesta/wiki/Supported-Music-Providers)
- [Playlists](https://github.com/V1ck3s/octo-fiesta/wiki/Playlists)
- [API Endpoints](https://github.com/V1ck3s/octo-fiesta/wiki/API-Endpoints)
- [Development & Contributing](https://github.com/V1ck3s/octo-fiesta/wiki/Development-and-Contributing)

> **Need help?** Please check the [Wiki](https://github.com/V1ck3s/octo-fiesta/wiki) before opening an issue.

## Contributing

Contributions are welcome! See the [Development & Contributing](https://github.com/V1ck3s/octo-fiesta/wiki/Development-and-Contributing) guide.

```bash
# Build
dotnet build

# Run tests
dotnet test
```

## License

GPL-3.0

## Acknowledgments

- [Navidrome](https://www.navidrome.org/) - The excellent self-hosted music server
- [Deezer](https://www.deezer.com/) - Music streaming service
- [Qobuz](https://www.qobuz.com/) - Hi-Res music streaming service
- [SquidWTF](https://squid.wtf/) - Third-party music API service
- [Yandex Music](https://music.yandex.com) - Music streaming service
- [Subsonic API](http://www.subsonic.org/pages/api.jsp) - The API specification
