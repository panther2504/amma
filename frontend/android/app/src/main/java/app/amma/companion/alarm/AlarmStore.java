package app.amma.companion.alarm;

import android.content.Context;
import android.content.SharedPreferences;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/** Keeps the scheduled alarms (to restore them after a reboot) and the "Done" taps made while the app was closed. */
public final class AlarmStore {
    private static final String PREFS = "amma_alarms";

    private AlarmStore() {}

    private static SharedPreferences prefs(Context c) {
        return c.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    public static synchronized JSONArray schedule(Context c) {
        try { return new JSONArray(prefs(c).getString("schedule", "[]")); } catch (JSONException e) { return new JSONArray(); }
    }

    public static synchronized void saveSchedule(Context c, JSONArray a) {
        prefs(c).edit().putString("schedule", a.toString()).apply();
    }

    public static synchronized void addAction(Context c, JSONObject action) {
        try {
            JSONArray a = new JSONArray(prefs(c).getString("actions", "[]"));
            a.put(action);
            prefs(c).edit().putString("actions", a.toString()).apply();
        } catch (JSONException ignored) { }
    }

    // ---- Sound & quiet time (this phone only) ----

    public static synchronized JSONObject sound(Context c) {
        try { return new JSONObject(prefs(c).getString("sound", "{}")); } catch (JSONException e) { return new JSONObject(); }
    }

    public static synchronized void saveSound(Context c, JSONObject s) {
        prefs(c).edit().putString("sound", s.toString()).apply();
    }

    /** How long an alarm rings, in milliseconds (default 45 s). */
    public static long ringMillis(Context c) {
        int s = sound(c).optInt("ringSeconds", 45);
        return Math.max(10, Math.min(120, s)) * 1000L;
    }

    /** True while "Quiet now" is on or inside the daily quiet hours. */
    public static boolean isQuietNow(Context c) {
        JSONObject s = sound(c);
        long now = System.currentTimeMillis();
        if (s.optLong("quietUntil", 0) > now) return true;
        if (!s.optBoolean("dailyEnabled", false)) return false;
        int start = s.optInt("dailyStart", 22 * 60), end = s.optInt("dailyEnd", 6 * 60 + 30);
        java.util.Calendar cal = java.util.Calendar.getInstance();
        int m = cal.get(java.util.Calendar.HOUR_OF_DAY) * 60 + cal.get(java.util.Calendar.MINUTE);
        if (start == end) return false;
        return start < end ? (m >= start && m < end) : (m >= start || m < end); // overnight window
    }

    /** Returns and clears the actions recorded by the native alarm screen / notification buttons. */
    public static synchronized JSONArray takeActions(Context c) {
        JSONArray a;
        try { a = new JSONArray(prefs(c).getString("actions", "[]")); } catch (JSONException e) { a = new JSONArray(); }
        prefs(c).edit().putString("actions", "[]").apply();
        return a;
    }
}
