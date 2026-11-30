package io.ref12.medusa

import android.app.Application
import java.io.File
import java.util.concurrent.Executors

class MedusaApp : Application() {
    lateinit var settings: Settings
        private set
    lateinit var fetcher: YtDlpFetcher
        private set
    val sources by lazy { io.ref12.medusa.node.SourceResolver(fetcher) }
    lateinit var media: MediaStore
        private set
    lateinit var jobs: JobManager
        private set
    lateinit var ocr: OcrManager
        private set
    /** Where /v1 downloads, /v2 runs and the index node's downloads take their turn. */
    val gate by lazy { WorkGate { GateLimits(settings.heavyRuns, settings.lightRuns) } }
    /** The /v2 capability API: pairing, tool runs, workspaces. */
    val v2 by lazy { io.ref12.medusa.v2.V2Services(this) }
    lateinit var trackDl: TrackDownloads
        private set

    private fun isOnline(): Boolean = try {
        val cm = getSystemService(android.net.ConnectivityManager::class.java)
        cm.getNetworkCapabilities(cm.activeNetwork)?.hasCapability(android.net.NetworkCapabilities.NET_CAPABILITY_INTERNET) == true
    } catch (e: Exception) { true }

    /** Medusa screens currently on screen (main thread only), and when the last one went away. */
    @Volatile var visibleScreens = 0
        private set
    @Volatile var lastUiLeft = System.currentTimeMillis()
        private set

    val updates: UpdateManager by lazy {
        UpdateManager(BuildConfig.VERSION_NAME, cacheDir, HttpUpdateSource(), PackageApkInstaller(this),
            Executors.newSingleThreadExecutor(), System::currentTimeMillis,
            { settings.autoUpdateCheck }, { settings.lastAppUpdateCheck }, { settings.lastAppUpdateCheck = it },
            { jobs.activeCount() + ocr.activeCount() > 0 })
    }

    override fun onCreate() {
        super.onCreate()
        settings = Settings(this)
        fetcher = YtDlpFetcher(this, settings)
        val root = File(filesDir, "data")
        media = MediaStore(root)
        // One job at a time: yt-dlp is heavy and the phone is small.
        jobs = JobManager(Storage(root), media, fetcher, Executors.newSingleThreadExecutor(), { settings.titleLanguage() }, onNoSubtitles = { id -> settings.setOcrOffered(id, true) },
            onVideoDone = { jobId, mediaId -> val ns = io.ref12.medusa.node.NodeSettings(this); if (ns.storeQueue.finished(jobId, mediaId) != null) io.ref12.medusa.node.IndexStoreWorker.enqueue(this, ns)
                try { if (io.ref12.medusa.store.LibrarySettings(this).uploadLibrary) io.ref12.medusa.store.LibraryWorker.enqueue(this, mediaId) } catch (e: Exception) { /* uploading is optional */ } },
            gate = gate)
        ocr = OcrManager(this, media)
        // 1.11.1: library storage with no R2 keys and a Nexis key loads them from medusa/config/library.json, once, in the background
        Thread {
            try {
                val ns = io.ref12.medusa.node.NodeSettings(this)
                io.ref12.medusa.store.LibraryConfig.autoLoad(io.ref12.medusa.store.LibrarySettings(this), { ns.vault.load()?.let { io.ref12.medusa.store.NexisClient(it) } }) { ns.log(it) }
            } catch (e: Exception) { /* optional */ }
        }.apply { isDaemon = true }.start()
        io.ref12.medusa.node.CrashRedaction.install(filesDir, BuildConfig.VERSION_NAME)
        try { io.ref12.medusa.node.NodeWorker.schedule(this, io.ref12.medusa.node.NodeSettings(this)) } catch (e: Exception) { /* the node is optional */ }
        try { io.ref12.medusa.node.StatusNotifier.watch(this) } catch (e: Exception) { /* status updates are optional */ }
        val mainHandler = android.os.Handler(android.os.Looper.getMainLooper())
        trackDl = TrackDownloads(
            onDevice = { id, t -> media.get(id)?.let { m -> TrackDevice.onDevice(m, t) { l -> media.loadTrack(id, l) != null } } ?: false },
            load = { id, t -> (if (t.added) jobs.subtitlesFor(id, t.language, t.trackId) else jobs.subtitlesFor(id, t.language))
                ?: throw FetchException("This item no longer exists", Codes.NO_CAPTIONS) },
            online = ::isOnline, executor = Executors.newSingleThreadExecutor(), post = { f -> mainHandler.post { f() } })
        // one-off device-language titles for items downloaded before 1.5.2: in the background, one at a time
        Thread {
            val lang = settings.titleLanguage() ?: return@Thread
            TitleBackfill(
                ids = { media.list().filter { Titles.supportsLocalized(it.extractor) }.map { it.mediaId } },
                needs = { settings.titleChecked(it) != lang },
                busy = { jobs.activeCount() > 0 },
                lookup = { id -> jobs.refreshTitle(id, done = { l -> settings.titleChecked(id) == l }, mark = { l -> settings.setTitleChecked(id, l) }) },
            ).run()
        }.apply { isDaemon = true; name = "title-backfill" }.start()
        // the server is up whenever a Medusa screen is: start it when one opens, and time the keep-alive from when the last one closes
        registerActivityLifecycleCallbacks(object : android.app.Application.ActivityLifecycleCallbacks {
            override fun onActivityStarted(activity: android.app.Activity) {
                visibleScreens++
                try { HelperService.start(this@MedusaApp) } catch (e: Exception) { HelperService.lastError = e.message }
            }
            override fun onActivityStopped(activity: android.app.Activity) {
                visibleScreens = maxOf(0, visibleScreens - 1)
                lastUiLeft = System.currentTimeMillis()
            }
            override fun onActivityCreated(activity: android.app.Activity, savedInstanceState: android.os.Bundle?) {}
            override fun onActivityResumed(activity: android.app.Activity) {}
            override fun onActivityPaused(activity: android.app.Activity) {}
            override fun onActivitySaveInstanceState(activity: android.app.Activity, outState: android.os.Bundle) {}
            override fun onActivityDestroyed(activity: android.app.Activity) {}
        })
    }
}

val android.content.Context.app get() = applicationContext as MedusaApp
