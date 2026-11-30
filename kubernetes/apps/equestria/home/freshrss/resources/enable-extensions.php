<?php
// Turns the pinned extensions on for every FreshRSS user, without a UI.
//
// Run by the sync-config initContainer on every pod start, with the app image's
// PHP. Every extension in resources/install-extensions.sh is `user`-type, and
// FreshRSS enables those ONLY from each user's own config
// (data/users/<user>/config.php, key extensions_enabled) -- the system config's
// extensions_enabled is consulted for `system`-type extensions alone. So this:
//
//  1. writes data/config-user.custom.php, which FreshRSS merges into the config
//     of every user it CREATES (OIDC users are auto-registered on first login,
//     see http_auth_auto_register in config.php), and
//  2. adds each extension to every EXISTING user's extensions_enabled -- but
//     only when that user has no entry for it yet. An extension a user switched
//     off is stored as false and stays off; this never overrides a choice.
//
// Keys are the `name` field of each extension's metadata.json, not the
// directory name.
//
// This file is mounted from a ConfigMap with Flux substitution disabled
// (../kustomization.yaml), so PHP variables here are written normally.

$extensions = [
	'Webhook',
	'Title-Wrap',
	'ShowFeedID',
	'ReadingTime',
	'Quick Collapse',
	'Image Proxy',
	'Colorful List',
	'Extension Manager',
	'Recently Read',
	'Right-Click Actions',
	'Sticky Reader',
	'Silent Refresh',
];

$data = '/var/www/FreshRSS/data';
$defaults = array_fill_keys($extensions, true);

// 1. Defaults for users created from now on. Written through any existing file
//    (same reasoning as config.php in sync-config: no chmod, keep the owner).
$custom = $data . '/config-user.custom.php';
$customConfig = is_file($custom) ? (include $custom) : [];
if (!is_array($customConfig)) {
	$customConfig = [];
}
$customConfig['extensions_enabled'] = array_merge($defaults, $customConfig['extensions_enabled'] ?? []);
file_put_contents($custom, "<?php\nreturn " . var_export($customConfig, true) . ";\n");
echo "enable-extensions: wrote config-user.custom.php\n";

// 2. Existing users. `_` is FreshRSS's internal default-user stub, not a person.
foreach (glob($data . '/users/*/config.php') ?: [] as $file) {
	$user = basename(dirname($file));
	if ($user === '_') {
		continue;
	}
	$config = include $file;
	if (!is_array($config)) {
		echo "enable-extensions: WARN could not read $file, skipped\n";
		continue;
	}
	$enabled = is_array($config['extensions_enabled'] ?? null) ? $config['extensions_enabled'] : [];
	$added = array_diff_key($defaults, $enabled);
	if ($added === []) {
		echo "enable-extensions: $user already has every extension listed\n";
		continue;
	}
	$config['extensions_enabled'] = $enabled + $added;
	if (file_put_contents($file, "<?php\nreturn " . var_export($config, true) . ";\n") === false) {
		echo "enable-extensions: WARN could not write $file\n";
		continue;
	}
	echo "enable-extensions: $user += " . implode(', ', array_keys($added)) . "\n";
}
