use ash::vk;

#[derive(Debug)]
pub enum Error {
    /// The GPU failed (already recorded in `Gpu::failure`) or the run was told to stop.
    Stopped,
    /// A Vulkan call failed while creating something.
    Vk(vk::Result, String),
    /// A problem in the test or its environment.
    Msg(String),
}

pub type Result<T = ()> = std::result::Result<T, Error>;

impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        match self {
            Error::Stopped => write!(f, "stopped"),
            Error::Vk(r, at) => write!(f, "{at} failed: {r:?} ({})", r.as_raw()),
            Error::Msg(m) => write!(f, "{m}"),
        }
    }
}

impl From<String> for Error {
    fn from(s: String) -> Self {
        Error::Msg(s)
    }
}
impl From<&str> for Error {
    fn from(s: &str) -> Self {
        Error::Msg(s.into())
    }
}

/// Names the call that failed: `create_buffer(..).at("vkCreateBuffer")?`
pub trait At<T> {
    fn at(self, what: &str) -> Result<T>;
}
impl<T> At<T> for std::result::Result<T, vk::Result> {
    fn at(self, what: &str) -> Result<T> {
        self.map_err(|r| Error::Vk(r, what.into()))
    }
}

#[macro_export]
macro_rules! bail {
    ($($t:tt)*) => { return Err($crate::error::Error::Msg(format!($($t)*))) };
}
