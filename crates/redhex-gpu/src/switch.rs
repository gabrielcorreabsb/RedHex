//! The `REDHEX_*` on/off switches (`REDHEX_D3D12_DEBUG=1` and its siblings).

use std::ffi::OsStr;

/// Whether a switch's value turns it on: it is set, and is not `0`.
///
/// A switch used to be on whenever its variable existed, so `REDHEX_D3D12_WARP=0` (typed to switch it off, or left
/// over from comparing two runs) still selected the software adapter. Any other value keeps the old meaning.
fn value_is_on(value: Option<&OsStr>) -> bool {
    value.is_some_and(|v| v != "0")
}

/// [`asked!`]'s rule: only `1` turns it on.
pub(crate) fn asks_on(value: Option<&OsStr>) -> bool {
    value.is_some_and(|v| v == "1")
}

/// Whether the environment variable `name` switches something on.
pub(crate) fn on(name: &str) -> bool {
    value_is_on(std::env::var_os(name).as_deref())
}

/// A switch that is on unless its variable is `0`, read once; with
/// `REDHEX_AB` naming it (diagnostics builds, `crate::ab`), on and off while
/// the title runs.
#[cfg(windows)]
#[macro_export]
#[doc(hidden)]
macro_rules! toggled {
    ($name:literal) => {{
        #[cfg(feature = "diagnostics")]
        {
            static BIT: std::sync::OnceLock<Result<bool, u32>> = std::sync::OnceLock::new();
            match BIT.get_or_init(|| match $crate::ab::bit($name) {
                Some(bit) => Err(bit),
                None => Ok(std::env::var_os($name).is_none_or(|v| v != "0")),
            }) {
                Ok(on) => *on,
                Err(bit) => $crate::ab::on(*bit),
            }
        }
        #[cfg(not(feature = "diagnostics"))]
        {
            static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
            *ON.get_or_init(|| std::env::var_os($name).is_none_or(|v| v != "0"))
        }
    }};
}

/// A switch that is off unless its variable reads `1`, read once; with
/// `REDHEX_AB` naming it (diagnostics builds, `crate::ab`), on and off while
/// the title runs.
///
/// [`toggled!`]'s counterpart for switches whose new path is measured against
/// the old one and stays off until it is (only `1` turns it on, where an
/// empty or any other value leaves it off).
#[cfg(windows)]
#[macro_export]
#[doc(hidden)]
macro_rules! asked {
    ($name:literal) => {{
        #[cfg(feature = "diagnostics")]
        {
            static BIT: std::sync::OnceLock<Result<bool, u32>> = std::sync::OnceLock::new();
            match BIT.get_or_init(|| match $crate::ab::bit($name) {
                Some(bit) => Err(bit),
                None => Ok($crate::switch::asks_on(std::env::var_os($name).as_deref())),
            }) {
                Ok(on) => *on,
                Err(bit) => $crate::ab::on(*bit),
            }
        }
        #[cfg(not(feature = "diagnostics"))]
        {
            static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
            *ON.get_or_init(|| $crate::switch::asks_on(std::env::var_os($name).as_deref()))
        }
    }};
}

#[cfg(test)]
mod tests {
    use super::{asks_on, value_is_on};
    use std::ffi::OsStr;

    #[test]
    fn unset_is_off() {
        assert!(!value_is_on(None));
    }

    #[test]
    fn zero_is_off() {
        assert!(!value_is_on(Some(OsStr::new("0"))));
    }

    #[test]
    fn one_is_on() {
        assert!(value_is_on(Some(OsStr::new("1"))));
    }

    #[test]
    fn other_values_keep_their_old_meaning() {
        // Documented as `=1`; anything else that was on before stays on: only `0` is new.
        for value in ["", "true", "yes", "2", "00", " 0", "0 "] {
            assert!(value_is_on(Some(OsStr::new(value))), "{value:?}");
        }
    }

    /// [`asked!`] is the other way round: unset or anything but `1` leaves it
    /// off, so a switch whose new path is measured against the old one stays
    /// out of every run that did not ask for it.
    #[test]
    fn asked_is_on_only_for_one() {
        assert!(!asks_on(None));
        assert!(asks_on(Some(OsStr::new("1"))));
        for value in ["0", "", "true", "yes", "2", "01", " 1", "1 "] {
            assert!(!asks_on(Some(OsStr::new(value))), "{value:?}");
        }
    }
}
