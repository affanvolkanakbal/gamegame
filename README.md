# GameGame — Mini oyun salonu

GameGame is a browser-based arcade with keyboard and touch controls. Choose between four games: jump and duck through Dino Koşusu, dodge neon gates in Neon Kaçış, fly through falling hazards in Gökyüzü Pilotu, or steer Yakıt Rotası while collecting fuel and avoiding traffic. As your score rises, the level, speed, and obstacle frequency increase.

## Local website

The local .NET server serves the arcade at `http://127.0.0.1:4173`:

```powershell
dotnet run --project .\server\Teletext.Sports.Server.csproj
```

Gameplay runs in the browser and does not require an API key.

## Vercel deployment

The arcade is a self-contained static page in the repository root. Import the repository into Vercel with the root directory set to `./`, choose **Other** as the framework preset, leave the build and install commands empty, and set the output directory to `.`. No environment variables or build step are needed for the arcade.

The `.vercelignore` file excludes the legacy .NET server and RSS automation, which are not used by the arcade page.

To use a custom domain, add it to the Vercel project under **Settings → Domains**. DNS pointing to Vercel does not by itself attach the domain to the project; Vercel must show the domain as configured for that project.

## Legacy news feed automation

The RSS generator and sports API are retained from the previous site and are not displayed in the current arcade. `news_sources.json` starts empty intentionally. The feed generator uses RSS metadata only; it does not fetch article pages or copy full text.

Publicly accessible RSS does not automatically grant permission to republish its metadata, and this technical design cannot eliminate copyright or licensing risk. Add a feed only after confirming that its publisher's terms or an applicable open license permit the intended commercial display. Set `commercial_display_allowed` to `true` only after that review, and record the terms/license URL or a short permission reference in `permission_reference`. Keep `summary_allowed` false unless the source separately permits displaying summaries.

Each approved source has this shape:

```json
{
  "id": "publisher-id",
  "name": "Publisher name",
  "feed_url": "https://publisher.example/rss",
  "commercial_display_allowed": true,
  "permission_reference": "https://publisher.example/terms",
  "summary_allowed": false,
  "summary_max_chars": 150
}
```

`summary_max_chars` may be set from 1 to 150. The generator enforces the 150-character ceiling.

The hourly GitHub Actions workflow runs `scripts/fetch_news.py`, then commits `data/news.json` only when its content changes. It fetches RSS metadata only; the arcade does not currently display this generated feed.

To run the generator locally:

```powershell
python -m pip install -r requirements.txt
python scripts/fetch_news.py
```

GitHub Actions requires the workflow to be pushed to the repository's default branch with Actions enabled. For GitHub Pages, configure the site to publish from that branch.

