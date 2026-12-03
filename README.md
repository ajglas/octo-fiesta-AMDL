### Apple Music catalog and downloads
The Apple Music provider relies on an external service running the [AMDL](https://github.com/AMDL-Web/apple-music-downloader) server. Once authenticated in its WebUI, configure the options below:

Set `Subsonic__MusicService=AppleMusic` and `AppleMusic__Storefront` (for example `us`).
Octo-Fiesta uses the adjacent AMDL server's catalog API for search and metadata through
`AppleMusic__DownloaderUrl` (or `AppleMusic:DownloaderUrl` in `appsettings.json`). Set it
to the API base URL, including `/api/v1/`, for example
`http://amdl:18080/api/v1/`. AMDL reads Apple's catalog through its own client and does not
require an Apple developer token. Downloads use the same base URL.
The AMDL download output directory must be mounted at the same path in Octo-Fiesta so
the completed audio can enter Octo-Fiesta's normal tagging and library registration
pipeline. Both services must use compatible storefronts. This provider currently
supports song, album, artist and playlist metadata. Direct Apple Music streaming is not
implemented.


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
