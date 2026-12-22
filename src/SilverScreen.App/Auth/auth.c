#include <dlfcn.h>
#include <gtk/gtk.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef struct _WebKitNetworkSession WebKitNetworkSession;
typedef struct _WebKitCookieManager WebKitCookieManager;
typedef struct _WebKitWebView WebKitWebView;
typedef struct _WebKitSettings WebKitSettings;
typedef struct _SoupCookie SoupCookie;

typedef enum
{
    AUTH_WEBKIT_LOAD_STARTED = 0,
    AUTH_WEBKIT_LOAD_REDIRECTED = 1,
    AUTH_WEBKIT_LOAD_COMMITTED = 2,
    AUTH_WEBKIT_LOAD_FINISHED = 3
} AuthWebKitLoadEvent;

typedef WebKitNetworkSession*(*FnWebKitNetworkSessionNewEphemeral)(void);
typedef WebKitCookieManager*(*FnWebKitNetworkSessionGetCookieManager)(WebKitNetworkSession*);
typedef GType(* FnWebKitWebViewGetType)(void);
typedef WebKitSettings*(*FnWebKitWebViewGetSettings)(WebKitWebView*);
typedef void (*FnWebKitSettingsSetUserAgent)(WebKitSettings*, const gchar*);
typedef void (*FnWebKitWebViewLoadUri)(WebKitWebView*, const gchar*);
typedef void (*FnWebKitCookieManagerGetCookies)(
    WebKitCookieManager*, const gchar*, GCancellable*, GAsyncReadyCallback, gpointer);
typedef GList*(*FnWebKitCookieManagerGetCookiesFinish)(WebKitCookieManager*, GAsyncResult*, GError**);

typedef const char*(*FnSoupCookieGetString)(SoupCookie*);
typedef gboolean(* FnSoupCookieGetBool)(SoupCookie*);
typedef GDateTime*(*FnSoupCookieGetExpires)(SoupCookie*);
typedef void (*FnSoupCookieFree)(SoupCookie*);

typedef struct
{
    FnWebKitNetworkSessionNewEphemeral network_session_new_ephemeral;
    FnWebKitNetworkSessionGetCookieManager network_session_get_cookie_manager;
    FnWebKitWebViewGetType web_view_get_type;
    FnWebKitWebViewGetSettings web_view_get_settings;
    FnWebKitSettingsSetUserAgent settings_set_user_agent;
    FnWebKitWebViewLoadUri web_view_load_uri;
    FnWebKitCookieManagerGetCookies cookie_manager_get_cookies;
    FnWebKitCookieManagerGetCookiesFinish cookie_manager_get_cookies_finish;

    FnSoupCookieGetString cookie_get_domain;
    FnSoupCookieGetString cookie_get_name;
    FnSoupCookieGetString cookie_get_value;
    FnSoupCookieGetString cookie_get_path;
    FnSoupCookieGetBool cookie_get_http_only;
    FnSoupCookieGetBool cookie_get_secure;
    FnSoupCookieGetExpires cookie_get_expires;
    FnSoupCookieFree cookie_free;
} AuthWebKitApi;

static AuthWebKitApi g_api;

static void* dlopen_any(const char* const * names)
{
    for (size_t i = 0; names[i] != NULL; i++)
    {
        void* handle = dlopen(names[i], RTLD_LAZY | RTLD_LOCAL);
        if (handle != NULL)
        {
            return handle;
        }
    }
    return NULL;
}

static gboolean load_symbol(void* handle, const char* name, void** target)
{
    void* sym = dlsym(handle, name);
    if (sym == NULL)
    {
        fprintf(stderr, "SilverScreen: failed to resolve auth symbol %s: %s\n", name, dlerror());
        return FALSE;
    }
    *target = sym;
    return TRUE;
}

static gboolean load_webkit_and_soup(void)
{
    static const char* const webkit_names[] = {"libwebkitgtk-6.0.so.4", "libwebkitgtk-6.0.so", NULL};
    static const char* const soup_names[] = {"libsoup-3.0.so.0", "libsoup-3.0.so", NULL};

    void* webkit = dlopen_any(webkit_names);
    if (webkit == NULL)
    {
        fprintf(stderr, "SilverScreen: failed to load WebKitGTK 6.0 for authentication worker: %s\n", dlerror());
        return FALSE;
    }

    void* soup = dlopen_any(soup_names);
    if (soup == NULL)
    {
        fprintf(stderr, "SilverScreen: failed to load libsoup 3.0 for authentication worker: %s\n", dlerror());
        return FALSE;
    }

    if (!load_symbol(webkit, "webkit_network_session_new_ephemeral", (void**)&g_api.network_session_new_ephemeral) ||
        !load_symbol(webkit, "webkit_network_session_get_cookie_manager",
                     (void**)&g_api.network_session_get_cookie_manager) ||
        !load_symbol(webkit, "webkit_web_view_get_type", (void**)&g_api.web_view_get_type) ||
        !load_symbol(webkit, "webkit_web_view_get_settings", (void**)&g_api.web_view_get_settings) ||
        !load_symbol(webkit, "webkit_settings_set_user_agent", (void**)&g_api.settings_set_user_agent) ||
        !load_symbol(webkit, "webkit_web_view_load_uri", (void**)&g_api.web_view_load_uri) ||
        !load_symbol(webkit, "webkit_cookie_manager_get_cookies", (void**)&g_api.cookie_manager_get_cookies) ||
        !load_symbol(webkit, "webkit_cookie_manager_get_cookies_finish",
                     (void**)&g_api.cookie_manager_get_cookies_finish) ||
        !load_symbol(soup, "soup_cookie_get_domain", (void**)&g_api.cookie_get_domain) ||
        !load_symbol(soup, "soup_cookie_get_name", (void**)&g_api.cookie_get_name) ||
        !load_symbol(soup, "soup_cookie_get_value", (void**)&g_api.cookie_get_value) ||
        !load_symbol(soup, "soup_cookie_get_path", (void**)&g_api.cookie_get_path) ||
        !load_symbol(soup, "soup_cookie_get_http_only", (void**)&g_api.cookie_get_http_only) ||
        !load_symbol(soup, "soup_cookie_get_secure", (void**)&g_api.cookie_get_secure) ||
        !load_symbol(soup, "soup_cookie_get_expires", (void**)&g_api.cookie_get_expires) ||
        !load_symbol(soup, "soup_cookie_free", (void**)&g_api.cookie_free))
    {
        return FALSE;
    }

    return TRUE;
}

static const char* LOGIN_URI =
    "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F";

static const char* USER_AGENT =
    "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/150.0.0.0 Safari/537.36";

typedef struct
{
    WebKitCookieManager* cookie_manager;
    WebKitWebView* web_view;
    gboolean checking;
    gboolean check_pending;
    gboolean load_finished;
    guint debounce_timer_id;
} AuthState;

static gboolean is_youtube_domain(const char* domain)
{
    if (!domain || domain[0] == '\0') return FALSE;
    const char* host = (domain[0] == '.') ? domain + 1 : domain;
    if (g_ascii_strcasecmp(host, "youtube.com") == 0) return TRUE;
    size_t len = strlen(host);
    const char suffix[] = ".youtube.com";
    size_t suffix_len = sizeof(suffix) - 1;
    if (len > suffix_len && g_ascii_strcasecmp(host + (len - suffix_len), suffix) == 0)
    {
        return TRUE;
    }
    return FALSE;
}

static gboolean is_auth_cookie(const char* name)
{
    if (!name) return FALSE;
    return (g_ascii_strcasecmp(name, "SAPISID") == 0 ||
        g_ascii_strcasecmp(name, "__Secure-3PAPISID") == 0);
}

static gboolean is_companion_cookie(const char* name)
{
    if (!name) return FALSE;
    return (g_ascii_strcasecmp(name, "LOGIN_INFO") == 0 ||
        g_ascii_strcasecmp(name, "SID") == 0 ||
        g_ascii_strcasecmp(name, "SSID") == 0 ||
        g_ascii_strcasecmp(name, "HSID") == 0 ||
        g_ascii_strcasecmp(name, "__Secure-1PSID") == 0 ||
        g_ascii_strcasecmp(name, "__Secure-3PSID") == 0);
}

static void on_get_cookies_finish(GObject* source, GAsyncResult* result, gpointer user_data);
static void schedule_cookie_check(AuthState* state, guint delay_ms);

static gboolean on_debounce_timeout(gpointer user_data)
{
    AuthState* state = (AuthState*)user_data;
    state->debounce_timer_id = 0;
    if (state->checking)
    {
        state->check_pending = TRUE;
        return G_SOURCE_REMOVE;
    }
    state->checking = TRUE;
    g_api.cookie_manager_get_cookies(
        state->cookie_manager,
        "https://www.youtube.com/",
        NULL,
        on_get_cookies_finish,
        state);
    return G_SOURCE_REMOVE;
}

static void schedule_cookie_check(AuthState* state, guint delay_ms)
{
    if (state->debounce_timer_id != 0)
    {
        g_source_remove(state->debounce_timer_id);
    }
    state->debounce_timer_id = g_timeout_add(delay_ms, on_debounce_timeout, state);
}

static void on_get_cookies_finish(GObject* source, GAsyncResult* result, gpointer user_data)
{
    AuthState* state = (AuthState*)user_data;
    state->checking = FALSE;

    GError* error = NULL;
    GList* cookies = g_api.cookie_manager_get_cookies_finish(
        (WebKitCookieManager*)source, result, &error);

    if (error)
    {
        g_error_free(error);
        if (state->check_pending)
        {
            state->check_pending = FALSE;
            schedule_cookie_check(state, 100);
        }
        return;
    }

    gboolean has_auth = FALSE;
    gboolean has_companion = FALSE;

    for (GList* l = cookies; l != NULL; l = l->next)
    {
        SoupCookie* c = (SoupCookie*)l->data;
        const char* domain = g_api.cookie_get_domain(c);
        if (!is_youtube_domain(domain)) continue;

        const char* name = g_api.cookie_get_name(c);
        const char* value = g_api.cookie_get_value(c);
        if (!name || !value || value[0] == '\0') continue;

        if (is_auth_cookie(name)) has_auth = TRUE;
        if (is_companion_cookie(name)) has_companion = TRUE;
    }

    if (has_auth && (has_companion || state->load_finished))
    {
        GString* out = g_string_new("# Netscape HTTP Cookie File\n");

        for (GList* l = cookies; l != NULL; l = l->next)
        {
            SoupCookie* c = (SoupCookie*)l->data;
            const char* domain = g_api.cookie_get_domain(c);
            if (!is_youtube_domain(domain)) continue;

            const char* name = g_api.cookie_get_name(c);
            const char* value = g_api.cookie_get_value(c);
            const char* path = g_api.cookie_get_path(c);
            if (!name || !value || !domain) continue;

            if (strpbrk(name, "\t\r\n") || strpbrk(value, "\t\r\n") ||
                strpbrk(domain, "\t\r\n") || (path && strpbrk(path, "\t\r\n")))
            {
                continue;
            }

            if (!path || path[0] == '\0') path = "/";

            if (g_api.cookie_get_http_only(c))
            {
                g_string_append(out, "#HttpOnly_");
            }
            g_string_append(out, domain);
            g_string_append_c(out, '\t');
            g_string_append(out, (domain[0] == '.') ? "TRUE" : "FALSE");
            g_string_append_c(out, '\t');
            g_string_append(out, path);
            g_string_append_c(out, '\t');
            g_string_append(out, g_api.cookie_get_secure(c) ? "TRUE" : "FALSE");
            g_string_append_c(out, '\t');

            GDateTime* expires = g_api.cookie_get_expires(c);
            gint64 exp_unix = expires ? g_date_time_to_unix(expires) : 0;
            if (exp_unix < 0) exp_unix = 0;
            g_string_append_printf(out, "%" G_GINT64_FORMAT "\t", exp_unix);

            g_string_append(out, name);
            g_string_append_c(out, '\t');
            g_string_append(out, value);
            g_string_append_c(out, '\n');
        }

        fputs(out->str, stdout);
        fflush(stdout);
        g_string_free(out, TRUE);
        g_list_free_full(cookies, (GDestroyNotify)g_api.cookie_free);
        exit(0);
    }

    g_list_free_full(cookies, (GDestroyNotify)g_api.cookie_free);

    if (has_auth && !has_companion && !state->load_finished)
    {
        schedule_cookie_check(state, 500);
    }
    else if (state->check_pending)
    {
        state->check_pending = FALSE;
        schedule_cookie_check(state, 100);
    }
}

static void on_cookie_changed(WebKitCookieManager* cm, gpointer user_data)
{
    (void)cm;
    AuthState* state = (AuthState*)user_data;
    schedule_cookie_check(state, 150);
}

static void on_load_changed(WebKitWebView* wv, AuthWebKitLoadEvent event, gpointer user_data)
{
    (void)wv;
    AuthState* state = (AuthState*)user_data;
    if (event == AUTH_WEBKIT_LOAD_FINISHED)
    {
        state->load_finished = TRUE;
        schedule_cookie_check(state, 100);
    }
    else if (event == AUTH_WEBKIT_LOAD_STARTED)
    {
        state->load_finished = FALSE;
    }
}

static gboolean on_window_close_request(GtkWindow* window, gpointer user_data)
{
    (void)window;
    (void)user_data;
    exit(1);
    return TRUE;
}

static gboolean on_key_pressed(
    GtkEventControllerKey* controller,
    guint keyval,
    guint keycode,
    GdkModifierType state,
    gpointer user_data)
{
    (void)controller;
    (void)keycode;
    (void)state;
    (void)user_data;
    if (keyval == GDK_KEY_Escape)
    {
        exit(1);
    }
    return FALSE;
}

int run_auth_helper(void)
{
    if (!load_webkit_and_soup())
    {
        return 1;
    }

    if (!gtk_init_check())
    {
        fprintf(stderr, "SilverScreen: failed to initialize GTK for authentication worker\n");
        return 1;
    }

    GtkWidget* window = gtk_window_new();
    gtk_window_set_title(GTK_WINDOW(window), "Sign in to YouTube");
    gtk_window_set_default_size(GTK_WINDOW(window), 960, 720);

    WebKitNetworkSession* session = g_api.network_session_new_ephemeral();
    WebKitCookieManager* cookie_manager = g_api.network_session_get_cookie_manager(session);
    WebKitWebView* web_view = (WebKitWebView*)
        g_object_new(g_api.web_view_get_type(), "network-session", session, NULL);

    gtk_widget_set_hexpand(GTK_WIDGET(web_view), TRUE);
    gtk_widget_set_vexpand(GTK_WIDGET(web_view), TRUE);

    WebKitSettings* settings = g_api.web_view_get_settings(web_view);
    g_api.settings_set_user_agent(settings, USER_AGENT);

    gtk_window_set_child(GTK_WINDOW(window), GTK_WIDGET(web_view));

    AuthState* state = g_new0(AuthState, 1);
    state->cookie_manager = cookie_manager;
    state->web_view = web_view;

    g_signal_connect(window, "close-request", G_CALLBACK(on_window_close_request), NULL);

    GtkEventController* key_controller = gtk_event_controller_key_new();
    g_signal_connect(key_controller, "key-pressed", G_CALLBACK(on_key_pressed), NULL);
    gtk_widget_add_controller(GTK_WIDGET(window), key_controller);

    g_signal_connect(cookie_manager, "changed", G_CALLBACK(on_cookie_changed), state);
    g_signal_connect(web_view, "load-changed", G_CALLBACK(on_load_changed), state);

    g_api.web_view_load_uri(web_view, LOGIN_URI);
    gtk_window_present(GTK_WINDOW(window));

    GMainLoop* loop = g_main_loop_new(NULL, FALSE);
    g_main_loop_run(loop);
    return 1;
}
