//! Vulkan stress tests for AMD Radeon cards.
//! WARNING: this deliberately stresses the GPU and may hang the driver. Close games and save work first.
mod build_shaders;
mod error;
mod gpu;
mod host;
mod launcher;
mod meter;
mod plan;
mod platform;
mod record;
mod rng;
mod scene;
mod selftest;
mod shaders;
mod tests;

use clap::{Args, Parser, Subcommand};
use std::path::PathBuf;

/// Vulkan stress tests for AMD Radeon cards.
///
/// WARNING: this can hang the graphics driver or restart the PC. Close games and save your work first.
#[derive(Parser)]
#[command(version)]
struct Cli {
    #[command(subcommand)]
    command: Commands,
}
#[derive(Subcommand)]
enum Commands {
    /// Run a test; see `list` for the names
    Run(RunArgs),
    /// Run a fixed list of tests again and again, until it is stopped or a test fails
    Cycle {
        /// Length of each test, 5 to 180
        #[arg(short, long, default_value_t = 60.0)]
        seconds: f64,
        /// Folder for reports, frame times and sensor logs [default: logs in the repository]
        #[arg(long)]
        logs: Option<PathBuf>,
        /// Start even if a game is running
        #[arg(long)]
        force: bool,
        #[arg(long, hide = true)]
        stop_on_stdin: bool,
    },
    /// List the tests
    List,
    /// List GPU hangs the system recorded in the last 24 hours
    Hangs,
    /// Check the Vulkan layer, window and sensors. Needs well under a second of GPU time
    Selftest {
        /// Use the Khronos validation layer
        #[arg(long)]
        debug_layer: bool,
        #[arg(long)]
        no_window: bool,
        /// Cover a whole monitor for a moment, as most tests do
        #[arg(long, conflicts_with = "no_window")]
        full_screen: bool,
    },
    /// Show the folder of the reports and logs. Used by the GUI
    #[command(hide = true)]
    Logs,
    /// Compile the shaders again after changing one (needs Microsoft's DXC)
    BuildShaders {
        #[arg(long, env = "CLOCKMAXXER_DXC", default_value = "dxc")]
        dxc: PathBuf,
        /// Only this file, without .hlsl
        #[arg(long)]
        only: Option<String>,
    },
    /// Run one test in this process, without lock, game check or hang check. Used by `run`
    #[command(hide = true)]
    Host {
        test: String,
        #[arg(long, default_value_t = 60.0)]
        seconds: f64,
        #[arg(long)]
        parent: Option<u32>,
        #[arg(long)]
        logs: PathBuf,
        #[arg(long)]
        stem: Option<String>,
        #[arg(long)]
        debug_layer: bool,
        #[arg(long)]
        stop_on_stdin: bool,
        #[arg(long)]
        meet: Option<PathBuf>,
    },
}
#[derive(Args)]
struct RunArgs {
    #[arg(default_value = "quick")]
    test: String,
    /// Length, 5 to 180
    #[arg(short, long, default_value_t = launcher::MAX_SECONDS)]
    seconds: f64,
    /// More tests to run alongside, e.g. raster,vram
    #[arg(long, value_delimiter = ',')]
    side_load: Vec<String>,
    /// Folder for reports, frame times and sensor logs [default: logs in the repository]
    #[arg(long)]
    logs: Option<PathBuf>,
    /// Check that the test itself is valid Vulkan, with the Khronos validation layer. Not a stress result
    #[arg(long)]
    debug_layer: bool,
    /// Self-test for quick and game: skips one check on purpose; must end with exit code 3
    #[arg(long)]
    inject_fault: bool,
    /// Start even if a game is running
    #[arg(long)]
    force: bool,
    /// End early, with a verdict, when standard input closes. Used by the GUI
    #[arg(long, hide = true)]
    stop_on_stdin: bool,
    /// Windows: hardware video encode and decode
    #[arg(long)]
    video: bool,
    /// Windows: record the main screen with the hardware encoder. The recording is deleted
    #[arg(long)]
    capture: bool,
    /// Windows: play a video in Microsoft Edge on the second monitor, using a temporary profile
    #[arg(long)]
    second_screen: bool,
}

fn main() {
    let code = match Cli::parse().command {
        Commands::Run(a) => launcher::run(&launcher::Options {
            plan: plan::Plan::Custom([vec![a.test], a.side_load].concat()),
            seconds: a.seconds,
            logs: a.logs,
            validate: a.debug_layer,
            inject_fault: a.inject_fault,
            force: a.force,
            stop_on_stdin: a.stop_on_stdin,
            extras: launcher::Extras { video: a.video, capture: a.capture, second_screen: a.second_screen },
        }),
        Commands::Cycle { seconds, logs, force, stop_on_stdin } => launcher::run(&launcher::Options {
            plan: plan::Plan::Cycle,
            seconds,
            logs,
            validate: false,
            inject_fault: false,
            force,
            stop_on_stdin,
            extras: launcher::Extras::default(),
        }),
        Commands::List => {
            tests::TESTS.iter().for_each(|t| println!("{:<11} {}", t.name, t.about));
            0
        }
        Commands::Logs => {
            println!("{}", launcher::logs_folder(None).display());
            0
        }
        Commands::Hangs => launcher::list_hangs(),
        Commands::Selftest { debug_layer, no_window, full_screen } => {
            if debug_layer {
                // No other thread exists yet that could read the environment.
                gpu::validation::environment().iter().for_each(|(k, v)| unsafe { std::env::set_var(k, v) });
            }
            let show = match (no_window, full_screen) {
                (true, _) => selftest::Show::Nothing,
                (_, true) => selftest::Show::FullScreen,
                _ => selftest::Show::Window,
            };
            selftest::run(debug_layer, show)
        }
        Commands::BuildShaders { dxc, only } => build_shaders::run(&dxc, only.as_deref()),
        Commands::Host { test, seconds, parent, logs, stem, debug_layer, stop_on_stdin, meet } => match tests::find(&test) {
            Some(t) => {
                let validate = debug_layer;
                let o = host::Options { name: test, seconds, parent, logs, stem, validate, stop_on_stdin, meet };
                host::run(&o, t.view, t.run)
            }
            None => {
                println!("Unknown test: {test}");
                host::code::ERROR
            }
        },
    };
    std::process::exit(code);
}
